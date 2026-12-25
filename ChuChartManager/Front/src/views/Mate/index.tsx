import { computed, defineComponent, onMounted, ref, watch } from 'vue'
import { Select, TextInput, addToast, type SelectOption } from '@munet/ui'
import { useI18n } from 'vue-i18n'
import {
  getMateList,
  getMateThumbnailUrl,
  getMateWebGLDataUrl,
  type MateEntry,
} from '@/api/mate'
import EmotePlayerCanvas from '@/views/Emote/EmotePlayerCanvas'

function formatFileSize(bytes: number): string {
  return (bytes / 1024 / 1024).toFixed(2) + ' MB'
}

export default defineComponent({
  setup() {
    const { t } = useI18n()
    const loading = ref(true)
    const mates = ref<MateEntry[]>([])
    const selectedMate = ref<MateEntry | null>(null)
    const selectedSource = ref('')
    const search = ref('')
    const failedThumbnails = ref(new Set<string>())

    const sourceOptions = computed<SelectOption[]>(() => [
      { label: t('mate.allSources'), value: '' },
      ...Array.from(new Set(mates.value.map(mate => mate.assetDir)))
        .sort((left, right) => left.localeCompare(right))
        .map(source => ({ label: source, value: source })),
    ])
    const visibleMates = computed(() => {
      const q = search.value.trim().toLowerCase()
      return mates.value.filter(mate => {
        if (selectedSource.value && mate.assetDir !== selectedSource.value) return false
        if (!q) return true
        return mate.name.toLowerCase().includes(q)
          || mate.id.toLowerCase().includes(q)
          || String(mate.numericId).includes(q)
      })
    })
    const lipsyncCount = computed(() => selectedMate.value?.actions.filter(action => action.hasLipSync).length ?? 0)

    watch(visibleMates, (items) => {
      if (!selectedMate.value || !items.some(item => item.id === selectedMate.value?.id && item.assetDir === selectedMate.value?.assetDir))
        selectedMate.value = items[0] ?? null
    }, { immediate: true })

    async function loadMates() {
      loading.value = true
      try {
        mates.value = await getMateList()
      } catch (error: unknown) {
        const message = error instanceof Error ? error.message : String(error)
        addToast({ message, type: 'error' })
      } finally {
        loading.value = false
      }
    }

    function mateKey(mate: MateEntry): string {
      return `${mate.assetDir}/${mate.id}`
    }

    function markThumbnailFailed(mate: MateEntry) {
      failedThumbnails.value = new Set(failedThumbnails.value).add(mateKey(mate))
    }

    onMounted(loadMates)

    return () => (
      <div class="h-full flex flex-col of-hidden">
        <header class="flex items-center gap-3 px-5 py-3.5 border-b border-solid border-ccm-line bg-ccm-surface shrink-0">
          <div class="min-w-0 flex-1">
            <h2 class="text-lg font-bold m-0 flex items-center gap-2">
              <span class="i-mdi-account-heart-outline text-5.5 text-ccm-accent" />
              <span>{t('mate.title')}</span>
            </h2>
            <div class="text-xs text-ccm-dim mt-0.5 tabular-nums">{t('mate.count', { count: visibleMates.value.length })}</div>
          </div>
          <TextInput
            class="w-56! shrink-0"
            v-model:value={search.value}
            placeholder={t('resource.search')}
          />
          <Select
            class="w-44! shrink-0"
            options={sourceOptions.value}
            v-model:value={selectedSource.value}
          />
        </header>

        {loading.value ? (
          <div class="flex-1 flex items-center justify-center op-45">{t('common.loading')}</div>
        ) : visibleMates.value.length === 0 ? (
          <div class="flex-1 flex flex-col items-center justify-center text-ccm-faint">
            <span class="i-mdi-account-heart-outline text-14 mb-2 op-50" />
            <span>{t('mate.noData')}</span>
          </div>
        ) : (
          <div class="grid grid-cols-[minmax(18rem,21rem)_minmax(0,1fr)] flex-1 min-h-0">
            <aside class="of-y-auto cst p-3 border-r border-solid border-ccm-line bg-ccm-surface">
              <div class="grid grid-cols-[repeat(auto-fill,minmax(8.5rem,1fr))] gap-2.5">
                {visibleMates.value.map(mate => {
                  const key = mateKey(mate)
                  const active = selectedMate.value?.id === mate.id && selectedMate.value?.assetDir === mate.assetDir
                  const showThumbnail = mate.hasThumbnail && !failedThumbnails.value.has(key)
                  return (
                    <button
                      key={key}
                      type="button"
                      class={[
                        'block w-full h-auto! text-left p-0 of-hidden cursor-pointer rounded-xl border border-solid bg-ccm-glass color-inherit font-inherit transition-all',
                        active
                          ? 'border-ccm-accent bg-ccm-accent-soft'
                          : 'border-ccm-line hover:border-ccm-accent hover:bg-ccm-hover',
                      ]}
                      onClick={() => { selectedMate.value = mate }}
                    >
                      <div class="aspect-[25/16] bg-ccm-surface-2 flex items-center justify-center of-hidden">
                        {showThumbnail ? (
                          <img
                            src={getMateThumbnailUrl(mate)}
                            alt={mate.name}
                            loading="lazy"
                            class="w-full h-full object-contain"
                            onError={() => markThumbnailFailed(mate)}
                          />
                        ) : (
                          <span class="i-mdi-account-heart-outline text-10 op-25" />
                        )}
                      </div>
                      <div class="px-2.5 py-2 min-w-0">
                        <div class="text-sm font-medium truncate">{mate.name}</div>
                        <div class="text-xs text-ccm-dim truncate tabular-nums">{mate.assetDir} · ID {mate.numericId}</div>
                      </div>
                    </button>
                  )
                })}
              </div>
            </aside>

            <main class="min-w-0 min-h-0 of-y-auto cst p-5">
              {selectedMate.value && (
                <div class="max-w-5xl mx-auto">
                  <div class="flex items-start gap-3 mb-4">
                    <div class="min-w-0 flex-1">
                      <h3 class="text-lg font-bold m-0 truncate">{selectedMate.value.name}</h3>
                      <div class="text-xs text-ccm-dim mt-0.5">
                        {selectedMate.value.assetDir} / {selectedMate.value.id}
                      </div>
                    </div>
                    <div class="text-xs text-ccm-dim text-right shrink-0 tabular-nums">
                      <div>{formatFileSize(selectedMate.value.emoteFileSize)}</div>
                      <div>{t('mate.actionCount', { count: selectedMate.value.actions.length })}</div>
                    </div>
                  </div>

                  <EmotePlayerCanvas
                    dataUrl={getMateWebGLDataUrl(selectedMate.value)}
                    width={640}
                    height={640}
                  />

                  <section class="mt-4 rounded-xl border border-solid border-ccm-line bg-ccm-glass backdrop-blur-md p-4">
                    <div class="flex items-center gap-4 text-sm mb-2.5">
                      <span class="font-semibold">{t('mate.actions')}</span>
                      <span class="text-xs text-ccm-dim">{t('mate.lipsyncCount', { count: lipsyncCount.value })}</span>
                    </div>
                    <div class="grid grid-cols-[repeat(auto-fill,minmax(12rem,1fr))] gap-x-4 gap-y-1">
                      {selectedMate.value.actions.map(action => (
                        <div key={action.id} class="flex items-center gap-2 min-w-0 py-1.5 text-xs border-b border-solid border-ccm-line-subtle">
                          <span class="text-ccm-faint tabular-nums shrink-0">{action.type}</span>
                          <span class="truncate flex-1">{action.emote || t('mate.unnamedAction')}</span>
                          {action.hasLipSync && <span class="i-mdi-waveform text-4 text-ccm-dim shrink-0" title={t('mate.lipsync')} />}
                          {action.hasVoice && <span class="i-mdi-volume-high text-4 text-ccm-dim shrink-0" title={t('mate.voice')} />}
                        </div>
                      ))}
                    </div>
                  </section>
                </div>
              )}
            </main>
          </div>
        )}
      </div>
    )
  },
})
