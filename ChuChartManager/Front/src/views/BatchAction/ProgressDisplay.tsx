import { defineComponent, ref } from 'vue'
import { useI18n } from 'vue-i18n'

export const progressCurrent = ref(0)
export const progressAll = ref(100)
export const currentProcessItem = ref('')

export default defineComponent({
  setup() {
    const { t } = useI18n()
    return () => {
      const pct = progressAll.value > 0
        ? Math.floor((progressCurrent.value / progressAll.value) * 100)
        : 0
      return (
        <div class="h-full flex items-center justify-center">
          <div class="w-full max-w-xl rounded-2xl border border-solid border-ccm-line bg-ccm-glass backdrop-blur-md p-6 flex flex-col gap-3">
            <h3 class="text-lg font-bold m-0">{t('batch.executing')}</h3>
            <div class="text-sm tabular-nums">
              {t('batch.currentProgress')}: {progressCurrent.value} / {progressAll.value}
            </div>
            <div class="text-sm text-ccm-dim break-all min-h-5">
              {currentProcessItem.value && `${t('batch.currentProcessing')}: ${currentProcessItem.value}`}
            </div>
            <div class="w-full h-2 rounded-full bg-ccm-track overflow-hidden">
              <div
                class="h-full rounded-full bg-ccm-accent transition-all duration-300"
                style={{ width: `${pct}%` }}
              />
            </div>
            <div class="text-xs text-ccm-dim tabular-nums text-right">{pct}%</div>
          </div>
        </div>
      )
    }
  },
})
