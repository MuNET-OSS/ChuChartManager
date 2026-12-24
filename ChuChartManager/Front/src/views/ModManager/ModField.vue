<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Button, NumberInput, Select, TextInput } from '@munet/ui'
import { locale } from '@/locales'
import { generateRandomAimeCard } from '@/client/mod'
import type { AppleChuEnvironment, ConfigDiagnostic, MetaEntry } from '@/client/mod'

const props = defineProps<{
  path: string
  entry: MetaEntry
  values: Record<string, unknown>
  derived: Record<string, unknown>
  diagnostics: ConfigDiagnostic[]
  environment: AppleChuEnvironment
  aimeCard: string
  disabled?: boolean
}>()

const emit = defineEmits<{
  'update:value': [path: string, value: unknown]
  'update:aimeCard': [card: string]
  'refresh-environment': []
  'recording-change': [recording: boolean]
}>()

const { t } = useI18n()
const language = computed(() => (locale.value.startsWith('zh') ? 'zh' : 'en'))
const label = computed(() => props.entry.label?.[language.value] || props.entry.key)
const description = computed(() => props.entry.description?.[language.value] || '')
const placeholder = computed(() => props.entry.placeholder?.[language.value] || '')
const unitLabel = computed(() => props.entry.unit?.[language.value] || '')

const fieldError = computed(() =>
  props.diagnostics.find(d => d.level === 'error' && d.field === props.path)?.message ?? '',
)

const rawValue = computed(() => props.values[props.path])

function setValue(next: unknown) {
  emit('update:value', props.path, next)
}

const isTristate = computed(() =>
  props.entry.type === 'bool' && !!props.entry.optional && !!props.entry.derivedRule,
)

const tristateValue = computed<string>({
  get: () => {
    const v = rawValue.value
    if (v === true) return 'on'
    if (v === false) return 'off'
    return 'auto'
  },
  set: (next) => {
    if (next === 'on') setValue(true)
    else if (next === 'off') setValue(false)
    else setValue(null)
  },
})

const tristateOptions = computed(() => {
  const autoOn = Boolean(props.derived[props.path])
  return [
    { value: 'auto', label: autoOn ? t('mods.autoOn') : t('mods.autoOff') },
    { value: 'on', label: t('mods.on') },
    { value: 'off', label: t('mods.off') },
  ]
})

const boolValue = computed<boolean>({
  get: () => Boolean(rawValue.value),
  set: next => setValue(next),
})

const stringValue = computed<string>({
  get: () => (rawValue.value == null ? '' : String(rawValue.value)),
  set: (next) => {
    if (props.entry.optional) {
      setValue(next.trim().length === 0 ? null : next)
    }
    else {
      setValue(next)
    }
  },
})

const enumOptions = computed(() => (props.entry.options ?? []).map(o => ({
  value: o.value,
  label: o.label?.[language.value] || o.value,
})))

const enumValue = computed<string>({
  get: () => String(rawValue.value ?? props.entry.default ?? ''),
  set: next => setValue(next),
})

const optionalIntEnabled = computed<boolean>({
  get: () => rawValue.value != null,
  set: (enabled) => {
    if (!enabled) {
      setValue(null)
    }
    else {
      const fallback = Number(props.entry.enableDefault ?? props.entry.example ?? props.entry.min ?? 0)
      setValue(Number.isFinite(fallback) ? fallback : 0)
    }
  },
})

const intValue = computed<number>({
  get: () => Number(rawValue.value ?? props.entry.default ?? 0),
  set: next => setValue(Math.trunc(Number(next))),
})

const monitorOptions = computed(() =>
  props.environment.monitors.map(m => ({ value: m.index, label: m.label })),
)

const monitorValue = computed<number>({
  get: () => Number(rawValue.value ?? 0),
  set: next => setValue(Number(next)),
})

const arrayValue = computed<string[]>(() =>
  Array.isArray(rawValue.value) ? rawValue.value.map(item => String(item ?? '')) : [],
)

function updateArrayItem(index: number, next: string) {
  const items = [...arrayValue.value]
  items[index] = next
  setValue(items)
}

function addArrayItem() {
  setValue([...arrayValue.value, ''])
}

function removeArrayItem(index: number) {
  setValue(arrayValue.value.filter((_, idx) => idx !== index))
}

const recording = ref(false)

function keyEventToVkName(e: KeyboardEvent): string | null {
  const code = e.code
  if (code.startsWith('Key') && code.length === 4)
    return code[3].toUpperCase()
  if (code.startsWith('Digit') && code.length === 6) {
    const digit = code[5]
    return digit === '0' ? '0x30' : digit
  }
  if (/^F([1-9]|1[0-9]|2[0-4])$/.test(code))
    return code
  const map: Record<string, string> = {
    Backspace: 'Backspace',
    Tab: 'Tab',
    Enter: 'Enter',
    NumpadEnter: 'Enter',
    ShiftLeft: 'Shift',
    ShiftRight: 'Shift',
    ControlLeft: 'Ctrl',
    ControlRight: 'Ctrl',
    AltLeft: 'Alt',
    AltRight: 'Alt',
    Pause: 'Pause',
    CapsLock: 'CapsLock',
    Escape: 'Esc',
    Space: 'Space',
    PageUp: 'PageUp',
    PageDown: 'PageDown',
    End: 'End',
    Home: 'Home',
    ArrowLeft: 'Left',
    ArrowUp: 'Up',
    ArrowRight: 'Right',
    ArrowDown: 'Down',
    Insert: 'Insert',
    Delete: 'Delete',
    Semicolon: '0xBA',
    Equal: '0xBB',
    Comma: '0xBC',
    Minus: '0xBD',
    Period: '0xBE',
    Slash: '0xBF',
    Backquote: '0xC0',
    BracketLeft: '0xDB',
    Backslash: '0xDC',
    BracketRight: '0xDD',
    Quote: '0xDE',
  }
  return map[code] ?? null
}

function handleRecordKeydown(e: KeyboardEvent) {
  if (!recording.value) return
  e.preventDefault()
  e.stopPropagation()
  if (e.code === 'Escape') {
    stopRecording()
    return
  }
  const mapped = keyEventToVkName(e)
  if (mapped) {
    setValue(mapped)
    stopRecording()
  }
}

function startRecording() {
  if (recording.value) {
    stopRecording()
    return
  }
  recording.value = true
  emit('recording-change', true)
  window.addEventListener('keydown', handleRecordKeydown, true)
}

function stopRecording() {
  if (!recording.value) return
  recording.value = false
  emit('recording-change', false)
  window.removeEventListener('keydown', handleRecordKeydown, true)
}

onBeforeUnmount(stopRecording)

type AimeKind = 'com' | 'com_redirect' | 'default_file' | 'custom_file' | 'dll'

function classifyAime(val: unknown): AimeKind {
  const s = String(val ?? 'com').trim()
  const lower = s.toLowerCase()
  if (lower === 'com') return 'com'
  if (lower === 'file') return 'default_file'
  if (/^com\d+$/.test(lower)) return 'com_redirect'
  if (lower.endsWith('.txt')) return 'custom_file'
  if (lower.endsWith('.dll')) return 'dll'
  return 'com'
}

const aimeKind = ref<AimeKind>(classifyAime(rawValue.value))
const comRedirectPort = ref('4')
const aimeCustomPath = ref('')

function syncAimeFromProp() {
  const s = String(rawValue.value ?? 'com').trim()
  const kind = classifyAime(s)
  aimeKind.value = kind
  if (kind === 'com_redirect') {
    comRedirectPort.value = s.slice(3)
  }
  else if (kind === 'custom_file' || kind === 'dll') {
    aimeCustomPath.value = s
  }
}

watch(rawValue, () => {
  if (props.entry.type === 'aime_mode')
    syncAimeFromProp()
}, { immediate: true })

const aimeKindOptions = computed(() => [
  { value: 'com', label: t('mods.aimeComDefault') },
  { value: 'com_redirect', label: t('mods.aimeComRedirect') },
  { value: 'default_file', label: t('mods.aimeDefaultFile') },
  { value: 'custom_file', label: t('mods.aimeCustomFile') },
  { value: 'dll', label: t('mods.aimeExternalDll') },
])

function onAimeKindChange(next: string) {
  const kind = next as AimeKind
  aimeKind.value = kind
  if (kind === 'com') {
    setValue('com')
  }
  else if (kind === 'com_redirect') {
    const portNum = Number.parseInt(comRedirectPort.value, 10)
    const validPort = Number.isInteger(portNum) && portNum >= 1 && portNum <= 255 ? portNum : 4
    comRedirectPort.value = String(validPort)
    setValue(`com${validPort}`)
  }
  else if (kind === 'default_file') {
    setValue('file')
  }
  else if (kind === 'custom_file') {
    const path = aimeCustomPath.value.toLowerCase().endsWith('.txt')
      ? aimeCustomPath.value
      : 'DEVICE\\aime.txt'
    aimeCustomPath.value = path
    setValue(path)
  }
  else if (kind === 'dll') {
    const path = aimeCustomPath.value.toLowerCase().endsWith('.dll')
      ? aimeCustomPath.value
      : (props.environment.localDlls[0] || 'aimeio.dll')
    aimeCustomPath.value = path
    setValue(path)
  }
}

const comPortOptions = computed(() =>
  props.environment.comPorts.map(p => ({ value: String(p.port), label: p.label })),
)

function onComPortSelect(portStr: string) {
  comRedirectPort.value = portStr
  const n = Number.parseInt(portStr, 10)
  if (Number.isInteger(n) && n >= 1 && n <= 255)
    setValue(`com${n}`)
}

function onComPortInput(text: string) {
  comRedirectPort.value = text
  const n = Number.parseInt(text.trim(), 10)
  if (Number.isInteger(n) && n >= 1 && n <= 255)
    setValue(`com${n}`)
}

function onAimePathInput(text: string) {
  aimeCustomPath.value = text
  setValue(text)
}

function onAimeCardInput(text: string) {
  const cleaned = text.replace(/\D/g, '').slice(0, 20)
  emit('update:aimeCard', cleaned)
}

async function onRandomAimeCard() {
  try {
    const card = await generateRandomAimeCard()
    emit('update:aimeCard', card)
  }
  catch {
    const first = '012456789'[Math.floor(Math.random() * 9)]
    let rest = ''
    for (let i = 1; i < 20; i++) rest += Math.floor(Math.random() * 10)
    emit('update:aimeCard', first + rest)
  }
}

type ControllerKind = 'keyboard' | 'native' | 'dll' | 'split'

function classifyController(val: unknown): ControllerKind {
  const lower = String(val ?? 'keyboard').trim().toLowerCase()
  if (lower === 'keyboard') return 'keyboard'
  if (lower === 'native') return 'native'
  if (lower === 'split') return 'split'
  if (lower.endsWith('.dll')) return 'dll'
  return 'keyboard'
}

const ctrlKind = ref<ControllerKind>(classifyController(rawValue.value))
const ctrlDllPath = ref('')

function syncControllerFromProp() {
  const s = String(rawValue.value ?? 'keyboard').trim()
  const kind = classifyController(s)
  ctrlKind.value = kind
  if (kind === 'dll')
    ctrlDllPath.value = s
}

watch(rawValue, () => {
  if (props.entry.type === 'controller_mode')
    syncControllerFromProp()
}, { immediate: true })

const ctrlKindOptions = computed(() => [
  { value: 'keyboard', label: t('mods.ctrlKeyboard') },
  { value: 'native', label: t('mods.ctrlNative') },
  { value: 'dll', label: t('mods.ctrlExternalDll') },
  { value: 'split', label: t('mods.ctrlSplitDll') },
])

function onCtrlKindChange(next: string) {
  const kind = next as ControllerKind
  ctrlKind.value = kind
  if (kind === 'keyboard' || kind === 'native' || kind === 'split') {
    setValue(kind)
  }
  else {
    const path = ctrlDllPath.value.toLowerCase().endsWith('.dll')
      ? ctrlDllPath.value
      : (props.environment.localDlls[0] || 'chuniio.dll')
    ctrlDllPath.value = path
    setValue(path)
  }
}

function onCtrlDllInput(text: string) {
  ctrlDllPath.value = text
  setValue(text)
}

const chuniIo32Value = computed<string>({
  get: () => String(props.values['Cabinet.ChuniIo32'] ?? ''),
  set: next => emit('update:value', 'Cabinet.ChuniIo32', next.trim().length === 0 ? null : next),
})

const chuniIo64Value = computed<string>({
  get: () => String(props.values['Cabinet.ChuniIo64'] ?? ''),
  set: next => emit('update:value', 'Cabinet.ChuniIo64', next.trim().length === 0 ? null : next),
})

const chuniIo32Error = computed(() =>
  props.diagnostics.find(d => d.level === 'error' && d.field === 'Cabinet.ChuniIo32')?.message ?? '',
)

const chuniIo64Error = computed(() =>
  props.diagnostics.find(d => d.level === 'error' && d.field === 'Cabinet.ChuniIo64')?.message ?? '',
)

const localDllOptions = computed(() =>
  props.environment.localDlls.map(dll => ({ value: dll, label: dll })),
)
</script>

<template>
  <div v-if="entry.type === 'aime_mode'" class="field-item" :class="{ disabled }">
    <div class="field-row">
      <div class="field-label">{{ label }}</div>
      <div class="flex flex-col gap-2.5 min-w-0">
        <Select
          :value="aimeKind"
          :options="aimeKindOptions"
          class="w-full max-w-80"
          @update:value="onAimeKindChange(String($event))"
        />

        <div v-if="aimeKind === 'com_redirect'" class="sub-panel">
          <span class="text-xs c-ccm-text-dim shrink-0">{{ t('mods.comPort') }}</span>
          <Select
            v-if="comPortOptions.length"
            :value="comRedirectPort"
            :options="comPortOptions"
            class="min-w-52"
            @update:value="onComPortSelect(String($event))"
          />
          <span v-else class="text-xs c-ccm-text-dim">{{ t('mods.noComPorts') }}</span>
          <TextInput
            :value="comRedirectPort"
            placeholder="4"
            class="w-20"
            @update:value="onComPortInput"
          />
          <Button variant="ghost" size="small" @click="emit('refresh-environment')">
            <span class="i-mdi-refresh mr-1" />{{ t('mods.refreshComPorts') }}
          </Button>
        </div>

        <div v-if="aimeKind === 'default_file' || aimeKind === 'custom_file'" class="sub-panel flex-col items-stretch!">
          <div v-if="aimeKind === 'custom_file'" class="flex flex-wrap items-center gap-2">
            <TextInput
              :value="aimeCustomPath"
              placeholder="DEVICE\aime.txt"
              class="flex-1 min-w-56 max-w-96"
              @update:value="onAimePathInput"
            />
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <span class="text-xs c-ccm-text-dim shrink-0">{{ t('mods.virtualCard') }}</span>
            <TextInput
              :value="aimeCard"
              :placeholder="t('mods.virtualCardHint')"
              class="w-56 font-mono"
              @update:value="onAimeCardInput"
            />
            <Button variant="ghost" size="small" @click="onRandomAimeCard">
              <span class="i-mdi-dice-multiple-outline mr-1" />{{ t('mods.randomCard') }}
            </Button>
          </div>
        </div>

        <div v-if="aimeKind === 'dll'" class="sub-panel">
          <TextInput
            :value="aimeCustomPath"
            placeholder="aimeio.dll"
            class="flex-1 min-w-56 max-w-96"
            @update:value="onAimePathInput"
          />
          <Select
            v-if="localDllOptions.length"
            :value="localDllOptions.some(o => o.value === aimeCustomPath) ? aimeCustomPath : ''"
            :options="localDllOptions"
            :placeholder="t('mods.pickLocalDll')"
            class="min-w-40"
            @update:value="onAimePathInput(String($event))"
          />
        </div>

        <div v-if="fieldError" class="field-error">{{ fieldError }}</div>
      </div>
    </div>
  </div>

  <div v-else-if="entry.type === 'controller_mode'" class="field-item" :class="{ disabled }">
    <div class="field-row">
      <div class="field-label">{{ label }}</div>
      <div class="flex flex-col gap-2.5 min-w-0">
        <Select
          :value="ctrlKind"
          :options="ctrlKindOptions"
          class="w-full max-w-80"
          @update:value="onCtrlKindChange(String($event))"
        />

        <div v-if="ctrlKind === 'dll'" class="sub-panel">
          <TextInput
            :value="ctrlDllPath"
            placeholder="chuniio.dll"
            class="flex-1 min-w-56 max-w-96"
            @update:value="onCtrlDllInput"
          />
          <Select
            v-if="localDllOptions.length"
            :value="localDllOptions.some(o => o.value === ctrlDllPath) ? ctrlDllPath : ''"
            :options="localDllOptions"
            :placeholder="t('mods.pickLocalDll')"
            class="min-w-40"
            @update:value="onCtrlDllInput(String($event))"
          />
        </div>

        <div v-if="ctrlKind === 'split'" class="sub-panel flex-col items-stretch!">
          <div class="flex flex-wrap items-center gap-2">
            <span class="text-xs c-ccm-text-dim w-20 shrink-0">32-bit DLL</span>
            <TextInput
              v-model:value="chuniIo32Value"
              placeholder="chuniio_x86.dll"
              class="flex-1 min-w-52 max-w-80"
            />
            <Select
              v-if="localDllOptions.length"
              :value="localDllOptions.some(o => o.value === chuniIo32Value) ? chuniIo32Value : ''"
              :options="localDllOptions"
              :placeholder="t('mods.pickLocalDll')"
              class="min-w-40"
              @update:value="chuniIo32Value = String($event)"
            />
          </div>
          <div v-if="chuniIo32Error" class="field-error">{{ chuniIo32Error }}</div>

          <div class="flex flex-wrap items-center gap-2">
            <span class="text-xs c-ccm-text-dim w-20 shrink-0">64-bit DLL</span>
            <TextInput
              v-model:value="chuniIo64Value"
              placeholder="chuniio_x64.dll"
              class="flex-1 min-w-52 max-w-80"
            />
            <Select
              v-if="localDllOptions.length"
              :value="localDllOptions.some(o => o.value === chuniIo64Value) ? chuniIo64Value : ''"
              :options="localDllOptions"
              :placeholder="t('mods.pickLocalDll')"
              class="min-w-40"
              @update:value="chuniIo64Value = String($event)"
            />
          </div>
          <div v-if="chuniIo64Error" class="field-error">{{ chuniIo64Error }}</div>
        </div>

        <div v-if="fieldError" class="field-error">{{ fieldError }}</div>
      </div>
    </div>
  </div>

  <div v-else class="field-item" :class="{ disabled }">
    <div class="field-row">
      <div class="field-label">{{ label }}</div>
      <div class="flex flex-col gap-1.5 min-w-0">
        <div class="flex flex-wrap items-center gap-2 min-h-32px">
          <Select
            v-if="isTristate"
            v-model:value="tristateValue"
            :options="tristateOptions"
            class="w-full max-w-56"
          />

          <Select
            v-else-if="entry.type === 'enum' && enumOptions.length"
            v-model:value="enumValue"
            :options="enumOptions"
            class="w-full max-w-64"
          />

          <button
            v-else-if="entry.type === 'bool'"
            type="button"
            role="switch"
            :aria-checked="boolValue"
            class="ccm-switch"
            :class="{ on: boolValue }"
            @click="boolValue = !boolValue"
          >
            <span class="ccm-switch-track">
              <span class="ccm-switch-thumb" />
            </span>
            <span class="ccm-switch-label">{{ boolValue ? t('mods.on') : t('mods.off') }}</span>
          </button>

          <template v-else-if="entry.type === 'int' && entry.widget === 'monitor'">
            <Select
              v-if="monitorOptions.length"
              v-model:value="monitorValue"
              :options="monitorOptions"
              class="w-full max-w-72"
            />
            <template v-else>
              <NumberInput v-model:value="intValue" :min="entry.min ?? 0" :max="entry.max ?? 15" :step="1" class="w-36" />
              <span class="text-xs c-ccm-text-dim">{{ t('mods.monitorHint') }}</span>
            </template>
          </template>

          <template v-else-if="entry.type === 'int' && entry.optional">
            <button
              type="button"
              role="switch"
              :aria-checked="optionalIntEnabled"
              class="ccm-switch"
              :class="{ on: optionalIntEnabled }"
              @click="optionalIntEnabled = !optionalIntEnabled"
            >
              <span class="ccm-switch-track">
                <span class="ccm-switch-thumb" />
              </span>
              <span class="ccm-switch-label">{{ t('mods.enableOverride') }}</span>
            </button>
            <NumberInput
              v-if="optionalIntEnabled"
              v-model:value="intValue"
              :min="entry.min"
              :max="entry.max"
              :step="1"
              class="w-32"
            />
            <span v-if="optionalIntEnabled && unitLabel" class="text-xs c-ccm-text-dim">{{ unitLabel }}</span>
          </template>

          <NumberInput
            v-else-if="entry.type === 'int'"
            v-model:value="intValue"
            :min="entry.min"
            :max="entry.max"
            :step="1"
            class="w-full max-w-52"
          />

          <template v-else-if="entry.type === 'vk'">
            <TextInput
              v-model:value="stringValue"
              :placeholder="entry.optional ? placeholder || t('mods.clearKey') : 'F1'"
              class="w-36 font-mono"
            />
            <Button
              :variant="recording ? 'primary' : 'ghost'"
              size="small"
              @click="startRecording"
            >
              <span class="i-mdi-keyboard-outline mr-1 text-4" />
              {{ recording ? t('mods.recordingKey') : t('mods.recordKey') }}
            </Button>
            <Button
              v-if="entry.optional && rawValue != null"
              variant="ghost"
              size="small"
              @click="setValue(null)"
            >
              {{ t('mods.clearKey') }}
            </Button>
          </template>

          <div v-else-if="entry.type === 'string_array'" class="flex flex-col gap-1.5 w-full">
            <div v-for="(item, index) in arrayValue" :key="index" class="flex gap-1.5 items-center">
              <TextInput :value="item" class="flex-1 min-w-0" @update:value="updateArrayItem(index, $event)" />
              <Button
                variant="ghost"
                size="small"
                danger
                class="w-8 px-0! shrink-0"
                :title="t('mods.removeListItem')"
                @click="removeArrayItem(index)"
              >
                <span class="i-mdi-delete-outline text-4" />
              </Button>
            </div>
            <Button variant="ghost" size="small" class="self-start" @click="addArrayItem">
              <span class="i-mdi-plus mr-1" />{{ t('mods.addListItem') }}
            </Button>
          </div>

          <TextInput
            v-else
            v-model:value="stringValue"
            :placeholder="placeholder"
            class="w-full max-w-96"
          />
        </div>

        <div v-if="description" class="text-xs c-ccm-text-dim">{{ description }}</div>
        <div v-if="fieldError" class="field-error">{{ fieldError }}</div>
      </div>
    </div>
  </div>
</template>

<style lang="sass" scoped>
.field-item
  padding: 8px 0
  transition: opacity 0.2s

  &:first-child
    padding-top: 0

  &:last-child
    padding-bottom: 0

  & + &
    border-top: 1px solid var(--ccm-line-subtle)

  &.disabled
    opacity: 0.45
    pointer-events: none

.field-row
  display: grid
  grid-template-columns: minmax(7.5rem, 11.5rem) minmax(0, 1fr)
  gap: 12px
  align-items: start

.field-label
  font-size: 0.875rem
  line-height: 32px
  color: var(--ccm-text)
  word-break: break-word

.sub-panel
  display: flex
  flex-wrap: wrap
  align-items: center
  gap: 8px
  padding: 10px 12px
  border-radius: 10px
  background: var(--ccm-surface-2)
  border: 1px solid var(--ccm-line-subtle)

.field-error
  font-size: 0.75rem
  color: var(--ccm-danger)

.ccm-switch
  display: inline-flex
  align-items: center
  gap: 8px
  padding: 0
  border: 0
  background: transparent
  color: var(--ccm-text)
  font: inherit
  cursor: pointer

  &:hover .ccm-switch-track
    border-color: var(--ccm-accent)

.ccm-switch-track
  position: relative
  display: inline-flex
  align-items: center
  width: 38px
  height: 22px
  padding: 2px
  border-radius: 999px
  background: var(--ccm-surface-2)
  border: 1px solid var(--ccm-line-strong)
  transition: background-color 0.2s, border-color 0.2s

.ccm-switch-thumb
  width: 16px
  height: 16px
  border-radius: 999px
  background: var(--ccm-text-dim)
  transition: transform 0.2s cubic-bezier(0.4, 0, 0.2, 1), background-color 0.2s

.ccm-switch.on .ccm-switch-track
  background: var(--ccm-accent)
  border-color: var(--ccm-accent)

.ccm-switch.on .ccm-switch-thumb
  transform: translateX(16px)
  background: var(--ccm-accent-fg)

.ccm-switch-label
  font-size: 0.875rem
  color: var(--ccm-text-dim)
  transition: color 0.2s

.ccm-switch.on .ccm-switch-label
  color: var(--ccm-text)
</style>
