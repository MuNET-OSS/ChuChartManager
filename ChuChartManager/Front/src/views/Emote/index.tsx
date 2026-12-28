import { computed, defineComponent, ref, onMounted } from 'vue'
import { Button, TextInput, addToast } from '@munet/ui'
import { useI18n } from 'vue-i18n'
import {
  getEmoteDataList, launchViewer, getEmoteWebGLDataUrl,
  type EmoteDataItem,
} from '@/api/emote'
import EmotePlayerCanvas from './EmotePlayerCanvas'

function formatFileSize(bytes: number): string {
  return (bytes / 1024 / 1024).toFixed(2) + ' MB'
}

export default defineComponent({
  setup() {
    const { t } = useI18n()

    const loading = ref(false)
    const dataList = ref<EmoteDataItem[]>([])
    const selectedData = ref<EmoteDataItem | null>(null)
    const search = ref('')

    const filteredList = computed(() => {
      const q = search.value.trim().toLowerCase()
      if (!q) return dataList.value
      return dataList.value.filter(d =>
        (d.name || d.fileName).toLowerCase().includes(q)
        || String(d.id).includes(q)
        || d.assetDir.toLowerCase().includes(q)
      )
    })

    async function loadData() {
      loading.value = true
      try { dataList.value = await getEmoteDataList() }
      finally { loading.value = false }
    }

    async function handlePreview(item: EmoteDataItem) {
      try {
        await launchViewer(item.filePath)
        addToast({ message: t('emote.viewerLaunched'), type: 'success' })
      } catch (e: unknown) {
        const axiosErr = e as { response?: { data?: unknown }; message?: string }
        const msg = axiosErr?.response?.data
        addToast({
          message: typeof msg === 'string' ? msg : (
            (msg as { title?: string })?.title || axiosErr?.message || t('emote.launchFailed')
          ),
          type: 'error',
        })
      }
    }

    onMounted(loadData)

    const renderField = (label: string, value: string | number) => (
      <div class="min-w-0">
        <label class="text-xs text-ccm-dim mb-1 block">{label}</label>
        <div class="text-sm font-medium truncate">{value}</div>
      </div>
    )

    return () => (
      <div class="flex h-full of-hidden">
        <div class="w-76 flex-shrink-0 border-r border-solid border-ccm-line bg-ccm-surface flex flex-col">
          <div class="p-3.5 border-b border-solid border-ccm-line flex flex-col gap-2.5 shrink-0">
            <div class="flex items-center justify-between">
              <h3 class="text-base font-bold m-0 flex items-center gap-2">
                <span class="i-mdi-emoticon-outline text-5 text-ccm-accent" />
                <span>{t('emote.data')}</span>
              </h3>
              <span class="text-xs text-ccm-dim tabular-nums">{filteredList.value.length}</span>
            </div>
            <TextInput v-model:value={search.value} placeholder={t('resource.search')} />
          </div>

          <div class="flex-1 min-h-0 of-y-auto cst">
            {loading.value ? (
              <div class="text-center op-45 py-8">{t('common.loading')}</div>
            ) : filteredList.value.length === 0 ? (
              <div class="text-center op-45 py-8">{t('emote.noData')}</div>
            ) : filteredList.value.map(d => {
              const active = selectedData.value?.id === d.id && selectedData.value?.assetDir === d.assetDir
              return (
                <div
                  key={`${d.id}-${d.assetDir}`}
                  class={[
                    'px-3.5 py-2.5 cursor-pointer border-b border-solid border-ccm-line-subtle transition-colors',
                    active
                      ? 'bg-ccm-accent-soft border-l-3 border-l-ccm-accent'
                      : 'hover:bg-ccm-hover',
                  ]}
                  onClick={() => { selectedData.value = d }}
                >
                  <div class="text-sm font-medium truncate">{d.name || d.fileName}</div>
                  <div class="text-xs text-ccm-dim mt-0.5 flex items-center gap-1.5 flex-wrap tabular-nums">
                    <span>ID: {d.id}</span>
                    <span>·</span>
                    <span>{d.assetDir}</span>
                    <span>·</span>
                    <span>{formatFileSize(d.fileSize)}</span>
                  </div>
                </div>
              )
            })}
          </div>
        </div>

        <div class="flex-1 min-w-0 flex flex-col of-hidden">
          {selectedData.value ? (() => {
            const d = selectedData.value!
            return (
              <>
                <div class="flex items-center gap-3 px-5 py-3.5 border-b border-solid border-ccm-line bg-ccm-surface shrink-0">
                  <div class="min-w-0 flex-1">
                    <h2 class="text-lg font-bold m-0 truncate">{d.name || d.fileName}</h2>
                    <div class="text-xs text-ccm-dim mt-0.5">{t('emote.assetDir')}: {d.assetDir}</div>
                  </div>
                  <Button onClick={() => handlePreview(d)}>
                    <span class="i-mdi-play text-4 mr-1" />
                    {t('emote.preview')}
                  </Button>
                </div>
                <div class="flex-1 min-h-0 of-y-auto cst p-5">
                  <div class="max-w-4xl mx-auto flex flex-col gap-4">
                    <EmotePlayerCanvas
                      dataUrl={getEmoteWebGLDataUrl(d.filePath)}
                      width={640}
                      height={640}
                    />
                    <div class="grid grid-cols-2 gap-4 p-4 rounded-xl border border-solid border-ccm-line bg-ccm-glass backdrop-blur-md">
                      {renderField(t('emote.id'), d.id)}
                      {renderField(t('emote.name'), d.name || d.fileName)}
                      {renderField(t('emote.fileName'), d.fileName)}
                      {renderField(t('emote.fileSize'), formatFileSize(d.fileSize))}
                    </div>
                  </div>
                </div>
              </>
            )
          })() : (
            <div class="flex-1 flex items-center justify-center text-ccm-faint">
              <div class="text-center">
                <span class="i-mdi-emoticon-outline text-14 block mx-auto mb-2 op-50" />
                <span class="text-sm">{t('emote.data')}</span>
              </div>
            </div>
          )}
        </div>
      </div>
    )
  },
})
