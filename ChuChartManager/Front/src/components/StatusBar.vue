<script setup lang="ts">
import { statusText } from '@/store/status'
</script>

<template>
  <div class="px-3.5 py-1.5 min-h-7 flex items-center text-xs text-ccm-dim bg-ccm-surface border-t border-ccm-line-subtle border-t-solid shrink-0 truncate">
    {{ statusText }}
  </div>
</template>
