import { defineComponent, ref, computed } from 'vue'
import { Button, CheckBox, Modal, NumberInput, Select, addToast } from '@munet/ui'
import type { SelectOption } from '@munet/ui'
import { useI18n } from 'vue-i18n'
import ZoomablePreview from '@/components/ZoomablePreview'
import {
  openAfbFileDialog,
  openAfbFolderDialog,
  inspectDdsTarget,
  extractDds,
  getExtractedDdsPreviewUrl,
  openDdsOutputDir,
  type ExtractResult,
  type InspectTargetResult,
} from '@/api/ddsExtractor'
import {
  openToolsImageFileDialog,
  getToolsImagePreviewUrl,
  getImageInfo,
  convertImgToDds,
  type ImageInfoResult,
  type ConvertImgToDdsResult,
} from '@/api/imgToDds'

type ModalType = null | 'ddsExtractor' | 'imgToDds'

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / 1024 / 1024).toFixed(2)} MB`
}

function basename(path: string): string {
  return path.split(/[\\/]/).pop() || path
}

const CHECKERBOARD_STYLE = {
  backgroundImage:
    'linear-gradient(45deg, var(--ccm-line-subtle) 25%, transparent 25%), ' +
    'linear-gradient(-45deg, var(--ccm-line-subtle) 25%, transparent 25%), ' +
    'linear-gradient(45deg, transparent 75%, var(--ccm-line-subtle) 75%), ' +
    'linear-gradient(-45deg, transparent 75%, var(--ccm-line-subtle) 75%)',
  backgroundSize: '16px 16px',
  backgroundPosition: '0 0, 0 8px, 8px -8px, -8px 0px',
}

export default defineComponent({
  setup() {
    const { t } = useI18n()
    const activeModal = ref<ModalType>(null)

    // ===== DDS 提取器 =====
    const ddsPath = ref('')
    const ddsInspect = ref<InspectTargetResult | null>(null)
    const ddsInspectError = ref('')
    const ddsExtracting = ref(false)
    const ddsProgressDone = ref(0)
    const ddsProgressTotal = ref(0)
    const ddsCurrentFile = ref('')
    const ddsElapsedMs = ref<number | null>(null)
    const ddsResults = ref<ExtractResult[]>([])
    const selectedPreviewDds = ref<string | null>(null)

    const allExtractedDds = computed(() =>
      ddsResults.value.flatMap(r => r.files.map(file => ({
        file,
        name: basename(file),
        source: basename(r.sourceFile),
        outputDir: r.outputDir,
      })))
    )

    const totalExtractedCount = computed(() =>
      ddsResults.value.reduce((sum, r) => sum + r.ddsCount, 0)
    )

    const ddsFailedCount = computed(() =>
      ddsResults.value.filter(r => !!r.error).length
    )

    const ddsProgressPct = computed(() => {
      if (ddsProgressTotal.value <= 0) return 0
      return Math.min(100, Math.round((ddsProgressDone.value / ddsProgressTotal.value) * 100))
    })

    // ===== 图片转 DDS =====
    const imgPath = ref('')
    const imgInfo = ref<ImageInfoResult | null>(null)
    const converting = ref(false)
    const imgFormat = ref<'bc1' | 'bc3' | 'bc7'>('bc1')
    const imgWidth = ref(0)
    const imgHeight = ref(0)
    const generateMipMaps = ref(false)
    const lastConvertResult = ref<ConvertImgToDdsResult | null>(null)

    const tools = [
      { icon: 'i-mdi-package-variant', labelKey: 'ddsExtractor.title', descKey: 'ddsExtractor.desc', action: () => openModal('ddsExtractor') },
      { icon: 'i-mdi-image-multiple', labelKey: 'imgToDds.title', descKey: 'imgToDds.desc', action: () => openModal('imgToDds') },
    ]

    const formatOptions = computed<SelectOption[]>(() => [
      { label: t('imgToDds.bc1'), value: 'bc1' },
      { label: t('imgToDds.bc3'), value: 'bc3' },
      { label: t('imgToDds.bc7'), value: 'bc7' },
    ])

    const formatHint = computed(() => {
      switch (imgFormat.value) {
        case 'bc1': return t('imgToDds.bc1Hint')
        case 'bc3': return t('imgToDds.bc3Hint')
        case 'bc7': return t('imgToDds.bc7Hint')
      }
    })

    const targetWidth = computed(() => (imgWidth.value > 0 ? imgWidth.value : imgInfo.value?.width ?? 0))
    const targetHeight = computed(() => (imgHeight.value > 0 ? imgHeight.value : imgInfo.value?.height ?? 0))
    const dimNotMultipleOf4 = computed(() =>
      (targetWidth.value > 0 && targetWidth.value % 4 !== 0) ||
      (targetHeight.value > 0 && targetHeight.value % 4 !== 0)
    )

    const estimatedDdsBytes = computed(() => {
      const w = targetWidth.value
      const h = targetHeight.value
      if (w <= 0 || h <= 0) return 0
      const blocksX = Math.max(1, Math.ceil(w / 4))
      const blocksY = Math.max(1, Math.ceil(h / 4))
      const bytesPerBlock = imgFormat.value === 'bc1' ? 8 : 16
      const base = blocksX * blocksY * bytesPerBlock
      const header = imgFormat.value === 'bc7' ? 148 : 128
      return Math.round(header + base * (generateMipMaps.value ? 1.333 : 1))
    })

    function openModal(type: ModalType) {
      activeModal.value = type
    }

    function closeModal() {
      activeModal.value = null
    }

    async function loadDdsTarget(path: string) {
      ddsPath.value = path
      ddsInspect.value = null
      ddsInspectError.value = ''
      ddsResults.value = []
      ddsElapsedMs.value = null
      selectedPreviewDds.value = null
      if (!path) return
      try {
        ddsInspect.value = await inspectDdsTarget(path)
      } catch (e: any) {
        ddsInspectError.value = String(e?.response?.data || e?.message || t('ddsExtractor.failed'))
      }
    }

    async function selectDdsFile() {
      const path = await openAfbFileDialog()
      if (path) await loadDdsTarget(path)
    }

    async function selectDdsFolder() {
      const path = await openAfbFolderDialog()
      if (path) await loadDdsTarget(path)
    }

    async function handleExtractDds() {
      if (!ddsPath.value) {
        addToast({ message: t('ddsExtractor.noPath'), type: 'error' })
        return
      }
      ddsExtracting.value = true
      ddsResults.value = []
      selectedPreviewDds.value = null
      ddsElapsedMs.value = null
      const startedAt = performance.now()

      try {
        const queuedFiles = ddsInspect.value?.files ?? []
        if (queuedFiles.length > 1) {
          ddsProgressTotal.value = queuedFiles.length
          ddsProgressDone.value = 0
          for (const file of queuedFiles) {
            ddsCurrentFile.value = file.name
            const batch = await extractDds(file.path)
            ddsResults.value = [...ddsResults.value, ...batch]
            if (!selectedPreviewDds.value) {
              const first = batch.find(r => r.files.length > 0)?.files[0]
              if (first) selectedPreviewDds.value = first
            }
            ddsProgressDone.value++
          }
        } else {
          ddsProgressTotal.value = 1
          ddsProgressDone.value = 0
          ddsCurrentFile.value = basename(ddsPath.value)
          const batch = await extractDds(ddsPath.value)
          ddsResults.value = batch
          const first = batch.find(r => r.files.length > 0)?.files[0]
          if (first) selectedPreviewDds.value = first
          ddsProgressDone.value = 1
        }

        ddsElapsedMs.value = Math.max(1, Math.round(performance.now() - startedAt))
        const total = totalExtractedCount.value
        addToast({
          message: t('ddsExtractor.done', { count: total, files: ddsResults.value.length }),
          type: total > 0 ? 'success' : 'warning',
        })
      } catch (e: any) {
        const msg = e?.response?.data || e?.message || t('ddsExtractor.failed')
        addToast({ message: String(msg), type: 'error' })
      } finally {
        ddsCurrentFile.value = ''
        ddsExtracting.value = false
      }
    }

    async function handleOpenOutputDir(dir: string) {
      try {
        await openDdsOutputDir(dir)
      } catch (e: any) {
        addToast({ message: String(e?.response?.data || e?.message), type: 'error' })
      }
    }

    async function selectImgToDdsImage() {
      const path = await openToolsImageFileDialog()
      if (!path) return
      imgPath.value = path
      imgInfo.value = null
      lastConvertResult.value = null
      try {
        imgInfo.value = await getImageInfo(path)
      } catch {
        imgInfo.value = null
      }
    }

    function applySizePreset(size: number) {
      imgWidth.value = size
      imgHeight.value = size
    }

    async function handleConvert() {
      if (!imgPath.value) {
        addToast({ message: t('imgToDds.noImage'), type: 'error' })
        return
      }
      converting.value = true
      lastConvertResult.value = null
      try {
        const res = await convertImgToDds({
          sourcePath: imgPath.value,
          format: imgFormat.value,
          width: imgWidth.value || undefined,
          height: imgHeight.value || undefined,
          generateMipMaps: generateMipMaps.value,
        })
        lastConvertResult.value = res
        addToast({ message: t('imgToDds.success'), type: 'success' })
      } catch (e: any) {
        const msg = e?.response?.data || e?.message || t('imgToDds.failed')
        addToast({ message: String(msg), type: 'error' })
      } finally {
        converting.value = false
      }
    }

    const modalTitle = computed(() => {
      switch (activeModal.value) {
        case 'ddsExtractor': return t('ddsExtractor.title')
        case 'imgToDds': return t('imgToDds.title')
        default: return ''
      }
    })

    return () => (
      <div class="flex flex-col h-full p-6 of-y-auto cst">
        <h2 class="text-2xl font-bold mb-6 mt-0">{t('tools.title')}</h2>

        <div class="grid grid-cols-2 md:grid-cols-3 lg:grid-cols-4 gap-4 mb-6">
          {tools.map(tool => (
            <div
              key={tool.labelKey}
              class="flex flex-col items-center justify-center gap-3 p-6 rounded-xl cursor-pointer transition-all duration-200 border border-solid border-ccm-line-strong bg-ccm-glass hover:bg-ccm-hover hover:border-ccm-accent"
              onClick={tool.action}
            >
              <span class={[tool.icon, 'text-8 text-ccm-accent']} />
              <span class="text-sm text-center font-semibold">{t(tool.labelKey)}</span>
              <span class="text-xs text-center text-ccm-dim">{t(tool.descKey)}</span>
            </div>
          ))}
        </div>

        <Modal
          show={activeModal.value !== null}
          title={modalTitle.value}
          width="min(76vw, 56em)"
          onUpdateShow={(v) => { if (!v) closeModal() }}
        >
          {{
            default: () => activeModal.value === 'ddsExtractor' ? (
              <div class="grid grid-cols-1 md:grid-cols-[minmax(17rem,21rem)_minmax(0,1fr)] gap-5 p-1">
                {/* 左侧：输入、队列与进度 */}
                <div class="flex flex-col gap-3 min-w-0">
                  <p class="text-xs text-ccm-dim m-0">{t('ddsExtractor.desc')}</p>
                  <div class="flex items-center gap-2 flex-wrap">
                    <Button class="shrink-0 ws-nowrap" onClick={selectDdsFile} disabled={ddsExtracting.value}>
                      <span class="i-mdi-file-outline text-4 mr-1 shrink-0" />
                      {t('ddsExtractor.selectFile')}
                    </Button>
                    <Button class="shrink-0 ws-nowrap" onClick={selectDdsFolder} disabled={ddsExtracting.value}>
                      <span class="i-mdi-folder-outline text-4 mr-1 shrink-0" />
                      {t('ddsExtractor.selectFolder')}
                    </Button>
                  </div>
                  <div class="text-xs text-ccm-dim break-all select-text">
                    {ddsPath.value || t('ddsExtractor.noPathHint')}
                  </div>

                  {ddsInspectError.value && (
                    <div class="text-xs text-ccm-danger bg-ccm-danger-soft px-3 py-2 rounded-lg">
                      {ddsInspectError.value}
                    </div>
                  )}

                  {ddsInspect.value && (
                    <div class="rounded-lg bg-ccm-surface-2 border border-solid border-ccm-line-subtle p-2.5 flex flex-col gap-1.5">
                      <div class="flex items-center justify-between text-xs text-ccm-dim tabular-nums">
                        <span>{t('ddsExtractor.detectedFiles', { count: ddsInspect.value.files.length })}</span>
                        <span>{formatBytes(ddsInspect.value.totalSizeBytes)}</span>
                      </div>
                      {ddsInspect.value.files.length > 0 && (
                        <div class="max-h-28 of-y-auto cst flex flex-col gap-1">
                          {ddsInspect.value.files.map(f => (
                            <div key={f.path} class="flex items-center justify-between gap-2 text-xs">
                              <span class="truncate">{f.name}</span>
                              <span class="text-ccm-faint shrink-0 tabular-nums">{formatBytes(f.sizeBytes)}</span>
                            </div>
                          ))}
                        </div>
                      )}
                    </div>
                  )}

                  {(ddsExtracting.value || ddsResults.value.length > 0) && (
                    <div class="rounded-lg bg-ccm-surface-2 border border-solid border-ccm-line-subtle p-3 flex flex-col gap-2">
                      <div class="flex items-center justify-between text-xs font-medium">
                        <span>{ddsExtracting.value ? t('ddsExtractor.extracting') : t('ddsExtractor.summary')}</span>
                        <span class="text-ccm-dim tabular-nums">
                          {ddsProgressDone.value} / {ddsProgressTotal.value} ({ddsProgressPct.value}%)
                        </span>
                      </div>
                      <div class="w-full h-1.5 rounded-full bg-ccm-track of-hidden">
                        <div
                          class="h-full rounded-full bg-ccm-accent transition-all duration-200"
                          style={{ width: `${ddsProgressPct.value}%` }}
                        />
                      </div>
                      {ddsExtracting.value && ddsCurrentFile.value && (
                        <div class="text-xs text-ccm-dim truncate">
                          {t('ddsExtractor.processing', { file: ddsCurrentFile.value })}
                        </div>
                      )}
                      {!ddsExtracting.value && ddsElapsedMs.value !== null && (
                        <div class="flex items-center gap-3 text-xs text-ccm-dim tabular-nums flex-wrap">
                          <span class="text-ccm-success font-medium">
                            {t('ddsExtractor.extractedTotal', { count: totalExtractedCount.value })}
                          </span>
                          {ddsFailedCount.value > 0 && (
                            <span class="text-ccm-danger">
                              {t('ddsExtractor.failedCount', { count: ddsFailedCount.value })}
                            </span>
                          )}
                          <span>{ddsElapsedMs.value} ms</span>
                        </div>
                      )}
                      <div class="flex flex-col gap-1.5 max-h-36 of-y-auto cst">
                        {ddsResults.value.map((r, i) => (
                          <div key={i} class="text-xs flex flex-col gap-0.5 pt-1 border-t border-solid border-ccm-line-subtle first:border-t-none first:pt-0">
                            <div class="flex items-center justify-between gap-2">
                              <span class="font-medium truncate">{basename(r.sourceFile)}</span>
                              {r.error ? (
                                <span class="text-ccm-danger shrink-0">{r.error}</span>
                              ) : (
                                <span class="text-ccm-dim shrink-0 tabular-nums">{r.ddsCount} DDS</span>
                              )}
                            </div>
                            {r.outputDir && (
                              <div class="flex items-center justify-between gap-2 mt-0.5">
                                <span class="text-ccm-faint truncate">{r.outputDir}</span>
                                <span
                                  role="button"
                                  class="inline-flex items-center gap-1 px-2 py-0.5 rounded-md border border-solid border-ccm-accent/45 bg-ccm-accent-soft/50 hover:bg-ccm-accent-soft text-xs text-ccm-accent font-medium cursor-pointer shrink-0 ws-nowrap transition-colors"
                                  onClick={() => handleOpenOutputDir(r.outputDir)}
                                >
                                  <span class="i-mdi-folder-open-outline text-3.5 shrink-0" />
                                  <span>{t('ddsExtractor.openOutput')}</span>
                                </span>
                              </div>
                            )}
                          </div>
                        ))}
                      </div>
                    </div>
                  )}
                </div>

                {/* 右侧：DDS 纹理预览与缩略图列表 */}
                <div class="flex flex-col gap-3 min-w-0">
                  {allExtractedDds.value.length === 0 ? (
                    <div class="flex-1 min-h-60 rounded-xl border border-dashed border-ccm-line-strong flex flex-col items-center justify-center text-ccm-faint gap-2 p-6">
                      <span class="i-mdi-image-search-outline text-12 op-50" />
                      <span class="text-xs text-center">{t('ddsExtractor.previewEmpty')}</span>
                    </div>
                  ) : (
                    <>
                      {selectedPreviewDds.value && (
                        <div class="flex flex-col gap-1.5">
                          <div class="flex items-center justify-between gap-2 text-xs">
                            <span class="font-medium truncate">{basename(selectedPreviewDds.value)}</span>
                            <span class="text-ccm-dim shrink-0 tabular-nums">
                              {t('ddsExtractor.previewCount', { count: allExtractedDds.value.length })}
                            </span>
                          </div>
                          <ZoomablePreview
                            src={getExtractedDdsPreviewUrl(selectedPreviewDds.value)}
                            heightClass="h-56"
                          />
                        </div>
                      )}
                      <div class="grid grid-cols-[repeat(auto-fill,minmax(5.5rem,1fr))] gap-2 max-h-40 of-y-auto cst">
                        {allExtractedDds.value.map(item => {
                          const active = selectedPreviewDds.value === item.file
                          return (
                            <div
                              key={item.file}
                              role="button"
                              class={[
                                'p-1.5 rounded-lg border border-solid bg-ccm-surface text-left cursor-pointer transition-colors flex flex-col gap-1',
                                active ? 'border-ccm-accent bg-ccm-accent-soft' : 'border-ccm-line hover:border-ccm-accent/60',
                              ]}
                              onClick={() => { selectedPreviewDds.value = item.file }}
                            >
                              <div
                                class="aspect-square rounded of-hidden flex items-center justify-center"
                                style={CHECKERBOARD_STYLE}
                              >
                                <img
                                  src={getExtractedDdsPreviewUrl(item.file)}
                                  loading="lazy"
                                  class="w-full h-full object-contain"
                                />
                              </div>
                              <div class="text-11px truncate">{item.name}</div>
                            </div>
                          )
                        })}
                      </div>
                    </>
                  )}
                </div>
              </div>
            ) : activeModal.value === 'imgToDds' ? (
              <div class="grid grid-cols-1 md:grid-cols-[minmax(17rem,21rem)_minmax(0,1fr)] gap-5 p-1">
                {/* 左侧：参数配置 */}
                <div class="flex flex-col gap-3 min-w-0">
                  <p class="text-xs text-ccm-dim m-0">{t('imgToDds.desc')}</p>
                  <div class="flex items-center gap-2 min-w-0">
                    <Button class="shrink-0 ws-nowrap" onClick={selectImgToDdsImage} disabled={converting.value}>
                      <span class="i-mdi-image-outline text-4 mr-1 shrink-0" />
                      {t('imgToDds.selectImage')}
                    </Button>
                    <span class="text-xs text-ccm-dim min-w-0 flex-1 truncate" title={imgPath.value}>
                      {imgPath.value ? basename(imgPath.value) : t('imgToDds.noImage')}
                    </span>
                  </div>

                  <div>
                    <label class="block text-xs text-ccm-dim mb-1">{t('imgToDds.format')}</label>
                    <Select options={formatOptions.value} v-model:value={imgFormat.value} />
                    <div class="text-xs text-ccm-faint mt-1">{formatHint.value}</div>
                  </div>

                  <div class="flex gap-3">
                    <div class="flex-1 min-w-0">
                      <label class="block text-xs text-ccm-dim mb-1">
                        {t('imgToDds.width')}
                        <span class="op-60 ml-1">({t('imgToDds.auto')})</span>
                      </label>
                      <NumberInput v-model:value={imgWidth.value} min={0} max={8192} class="w-full" />
                    </div>
                    <div class="flex-1 min-w-0">
                      <label class="block text-xs text-ccm-dim mb-1">
                        {t('imgToDds.height')}
                        <span class="op-60 ml-1">({t('imgToDds.auto')})</span>
                      </label>
                      <NumberInput v-model:value={imgHeight.value} min={0} max={8192} class="w-full" />
                    </div>
                  </div>

                  <div class="flex items-center gap-1.5 flex-wrap">
                    {[0, 256, 512, 1024].map(size => (
                      <span
                        key={size}
                        role="button"
                        class={[
                          'px-2.5 py-1 rounded-md text-xs border border-solid cursor-pointer transition-colors shrink-0 ws-nowrap select-none',
                          imgWidth.value === size && imgHeight.value === size
                            ? 'bg-ccm-accent-soft border-ccm-accent text-ccm-accent'
                            : 'bg-transparent border-ccm-line-strong text-ccm-dim hover:bg-ccm-hover',
                        ]}
                        onClick={() => applySizePreset(size)}
                      >
                        {size === 0 ? t('imgToDds.originalSize') : `${size}×${size}`}
                      </span>
                    ))}
                  </div>

                  {dimNotMultipleOf4.value && (
                    <div class="text-xs text-ccm-danger bg-ccm-danger-soft px-3 py-2 rounded-lg">
                      {t('imgToDds.multipleOf4Warn')}
                    </div>
                  )}

                  <CheckBox v-model:value={generateMipMaps.value}>{t('imgToDds.generateMipMaps')}</CheckBox>

                  {(converting.value || lastConvertResult.value) && (
                    <div class="rounded-lg bg-ccm-surface-2 border border-solid border-ccm-line-subtle p-2.5 flex flex-col gap-1.5">
                      {converting.value ? (
                        <>
                          <div class="text-xs font-medium">{t('imgToDds.converting')}</div>
                          <div class="w-full h-1.5 rounded-full bg-ccm-track of-hidden">
                            <div class="h-full w-1/2 rounded-full bg-ccm-accent animate-pulse" />
                          </div>
                        </>
                      ) : lastConvertResult.value && (
                        <>
                          <div class="text-xs font-medium text-ccm-success flex items-center gap-1">
                            <span class="i-mdi-check-circle-outline text-4" />
                            <span>{t('imgToDds.success')}</span>
                          </div>
                          <div class="text-xs text-ccm-dim tabular-nums truncate">
                            {lastConvertResult.value.fileName} · {formatBytes(lastConvertResult.value.sizeBytes)} · {lastConvertResult.value.elapsedMs} ms
                          </div>
                        </>
                      )}
                    </div>
                  )}
                </div>

                {/* 右侧：源图预览与输出信息 */}
                <div class="flex flex-col gap-3 min-w-0">
                  {!imgPath.value ? (
                    <div class="flex-1 min-h-60 rounded-xl border border-dashed border-ccm-line-strong flex flex-col items-center justify-center text-ccm-faint gap-2 p-6">
                      <span class="i-mdi-image-multiple-outline text-12 op-50" />
                      <span class="text-xs">{t('imgToDds.noImage')}</span>
                    </div>
                  ) : (
                    <>
                      <ZoomablePreview
                        src={getToolsImagePreviewUrl(imgPath.value)}
                        heightClass="h-64"
                      />
                      <div class="grid grid-cols-2 gap-3 rounded-lg bg-ccm-surface-2 border border-solid border-ccm-line-subtle p-3">
                        <div>
                          <div class="text-xs text-ccm-dim">{t('imgToDds.sourceResolution')}</div>
                          <div class="text-sm font-medium tabular-nums mt-0.5">
                            {imgInfo.value ? `${imgInfo.value.width} × ${imgInfo.value.height}` : '--'}
                          </div>
                        </div>
                        <div>
                          <div class="text-xs text-ccm-dim">{t('imgToDds.sourceInfo')}</div>
                          <div class="text-sm font-medium tabular-nums mt-0.5">
                            {imgInfo.value ? `${imgInfo.value.format} · ${formatBytes(imgInfo.value.fileSizeBytes)}` : '--'}
                          </div>
                        </div>
                        <div>
                          <div class="text-xs text-ccm-dim">{t('imgToDds.outputResolution')}</div>
                          <div class="text-sm font-medium tabular-nums mt-0.5">
                            {targetWidth.value > 0 && targetHeight.value > 0 ? `${targetWidth.value} × ${targetHeight.value}` : '--'}
                          </div>
                        </div>
                        <div>
                          <div class="text-xs text-ccm-dim">{t('imgToDds.estimatedSize')}</div>
                          <div class="text-sm font-medium tabular-nums mt-0.5">
                            {estimatedDdsBytes.value > 0 ? `~${formatBytes(estimatedDdsBytes.value)}` : '--'}
                          </div>
                        </div>
                      </div>
                    </>
                  )}
                </div>
              </div>
            ) : null,
            actions: () => activeModal.value === 'ddsExtractor' ? (
              <>
                <Button class="shrink-0 ws-nowrap" onClick={closeModal}>{t('common.cancel')}</Button>
                <Button
                  class="shrink-0 ws-nowrap"
                  onClick={handleExtractDds}
                  ing={ddsExtracting.value}
                  disabled={!ddsPath.value || !!ddsInspectError.value || (ddsInspect.value !== null && ddsInspect.value.files.length === 0)}
                >
                  {t('ddsExtractor.extract')}
                </Button>
              </>
            ) : activeModal.value === 'imgToDds' ? (
              <>
                <Button class="shrink-0 ws-nowrap" onClick={closeModal}>{t('common.cancel')}</Button>
                <Button class="shrink-0 ws-nowrap" onClick={handleConvert} ing={converting.value} disabled={!imgPath.value}>
                  {converting.value ? t('imgToDds.converting') : t('imgToDds.convert')}
                </Button>
              </>
            ) : null,
          }}
        </Modal>
      </div>
    )
  },
})
