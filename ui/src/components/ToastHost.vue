<script setup lang="ts">
import { toasts } from '../toast'
</script>

<template>
  <div class="toast-host" aria-live="polite" role="status">
    <TransitionGroup name="toast">
      <div v-for="toast in toasts" :key="toast.id" class="toast g-float" :class="`is-${toast.tone}`" data-test="toast">
        {{ toast.text }}
      </div>
    </TransitionGroup>
  </div>
</template>

<style scoped>
.toast-host {
  position: fixed;
  inset-inline: 0;
  /* At the top, under the top bar's own height: the bottom of the window is where the composer and the save
     bar live, and a sentence that lands on top of the box you are typing in is a sentence in the way. The top
     bar is `position: absolute` inside the page and the host is `fixed`, so this clears it by its own
     height rather than by stacking over it. */
  inset-block-start: calc(var(--topbar-h, 3.5rem) + var(--space-3));
  z-index: var(--layer-toast);
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  justify-items: center;
  gap: var(--space-2);
  pointer-events: none;
}

.toast {
  padding: var(--space-2) var(--space-5);
  border-radius: var(--radius-pill);
  font-size: var(--fs-ui);
  color: var(--text);
  box-shadow: var(--shadow-5);
}

.toast.is-error {
  color: var(--error-text);
}

.toast-enter-active,
.toast-leave-active {
  transition:
    opacity var(--motion-base) var(--ease),
    transform var(--motion-base) var(--ease);
}

.toast-enter-from,
.toast-leave-to {
  opacity: 0;
  transform: translateY(-0.5rem);
}
</style>
