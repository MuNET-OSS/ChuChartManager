import { defineComponent, ref, watch } from 'vue'

const CHECKERBOARD_STYLE = {
  backgroundImage:
    'linear-gradient(45deg, var(--ccm-line-subtle) 25%, transparent 25%), ' +
    'linear-gradient(-45deg, var(--ccm-line-subtle) 25%, transparent 25%), ' +
    'linear-gradient(45deg, transparent 75%, var(--ccm-line-subtle) 75%), ' +
    'linear-gradient(-45deg, transparent 75%, var(--ccm-line-subtle) 75%)',
  backgroundSize: '16px 16px',
  backgroundPosition: '0 0, 0 8px, 8px -8px, -8px 0px',
}

const MIN_SCALE = 0.25
const MAX_SCALE = 8

export default defineComponent({
  props: {
    src: { type: String, required: true },
    heightClass: { type: String, default: 'h-64' },
  },
  setup(props) {
    const scale = ref(1)
    const offsetX = ref(0)
    const offsetY = ref(0)
    const dragging = ref(false)
    let dragStartX = 0
    let dragStartY = 0
    let originX = 0
    let originY = 0

    function reset() {
      scale.value = 1
      offsetX.value = 0
      offsetY.value = 0
    }

    function clampScale(next: number) {
      return Math.min(MAX_SCALE, Math.max(MIN_SCALE, Math.round(next * 100) / 100))
    }

    function zoomBy(factor: number) {
      const next = clampScale(scale.value * factor)
      scale.value = next
      if (next <= 1) {
        offsetX.value = 0
        offsetY.value = 0
      }
    }

    function onWheel(e: WheelEvent) {
      e.preventDefault()
      zoomBy(e.deltaY < 0 ? 1.15 : 1 / 1.15)
    }

    function onPointerDown(e: PointerEvent) {
      if (e.button !== 0) return
      dragging.value = true
      dragStartX = e.clientX
      dragStartY = e.clientY
      originX = offsetX.value
      originY = offsetY.value
      ;(e.currentTarget as HTMLElement).setPointerCapture(e.pointerId)
    }

    function onPointerMove(e: PointerEvent) {
      if (!dragging.value) return
      offsetX.value = originX + (e.clientX - dragStartX)
      offsetY.value = originY + (e.clientY - dragStartY)
    }

    function onPointerUp(e: PointerEvent) {
      if (!dragging.value) return
      dragging.value = false
      try {
        ;(e.currentTarget as HTMLElement).releasePointerCapture(e.pointerId)
      } catch {}
    }

    watch(() => props.src, reset)

    return () => (
      <div
        class={[
          'relative rounded-lg border border-solid border-ccm-line-subtle flex items-center justify-center p-3 of-hidden select-none',
          props.heightClass,
          dragging.value ? 'cursor-grabbing' : 'cursor-grab',
        ]}
        style={CHECKERBOARD_STYLE}
        onWheel={onWheel}
        onDblclick={reset}
        onPointerdown={onPointerDown}
        onPointermove={onPointerMove}
        onPointerup={onPointerUp}
        onPointercancel={onPointerUp}
      >
        <img
          key={props.src}
          src={props.src}
          draggable={false}
          class="max-w-full max-h-full object-contain pointer-events-none"
          style={{
            transform: `translate(${offsetX.value}px, ${offsetY.value}px) scale(${scale.value})`,
            transition: dragging.value ? 'none' : 'transform 0.1s ease-out',
            imageRendering: scale.value >= 3 ? 'pixelated' : 'auto',
          }}
        />

        <div
          class="absolute bottom-2 right-2 z-2 flex items-center gap-0.5 px-1.5 py-0.5 rounded-lg bg-ccm-glass-strong backdrop-blur-md border border-solid border-ccm-line text-xs select-none"
          onPointerdown={(e: PointerEvent) => e.stopPropagation()}
          onDblclick={(e: MouseEvent) => e.stopPropagation()}
        >
          <span
            role="button"
            class="w-6 h-6 rounded flex items-center justify-center cursor-pointer hover:bg-ccm-hover transition-colors"
            onClick={() => zoomBy(1 / 1.25)}
          >
            <span class="i-mdi-minus text-3.5" />
          </span>
          <span
            role="button"
            class="px-1.5 py-0.5 rounded cursor-pointer hover:bg-ccm-hover tabular-nums text-ccm-dim transition-colors"
            onClick={reset}
          >
            {Math.round(scale.value * 100)}%
          </span>
          <span
            role="button"
            class="w-6 h-6 rounded flex items-center justify-center cursor-pointer hover:bg-ccm-hover transition-colors"
            onClick={() => zoomBy(1.25)}
          >
            <span class="i-mdi-plus text-3.5" />
          </span>
          {(scale.value !== 1 || offsetX.value !== 0 || offsetY.value !== 0) && (
            <span
              role="button"
              class="w-6 h-6 rounded flex items-center justify-center cursor-pointer hover:bg-ccm-hover text-ccm-dim hover:text-ccm-text transition-colors"
              onClick={reset}
            >
              <span class="i-mdi-fit-to-screen-outline text-3.5" />
            </span>
          )}
        </div>
      </div>
    )
  },
})
