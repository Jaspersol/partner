<script setup lang="ts">
import { nextTick, ref, watch } from 'vue'
import { t } from '../i18n'
import Icon from './Icon.vue'

/**
 * A glass panel centred over the page it belongs to.
 *
 * Absolutely positioned inside the nearest positioned ancestor (the view), so it covers that view and not the
 * rail. Esc and the scrim close it; focus moves in when it opens and back to what opened it when it closes.
 */
const props = withDefaults(defineProps<{ open: boolean; title: string; id?: string | undefined; wide?: boolean }>(), {
  id: undefined,
  wide: false,
})
const emit = defineEmits<{ close: [] }>()

const panel = ref<HTMLElement | null>(null)
let opener: HTMLElement | null = null

/**
 * Keeps Tab inside the panel while it is open.
 *
 * <para>
 * A drawer is a `role="dialog"` laid over a list that is still in the document and still focusable, so without
 * this a keyboard reader tabs straight out of the panel into rows they cannot see — the drawer is not modal in
 * the browser's sense (it is an overlay inside the page, not a `showModal()` dialog), so nothing else stops
 * them. Focus wraps at both ends rather than escaping.
 * </para>
 */
function onTab(event: KeyboardEvent): void {
  if (event.key !== 'Tab' || panel.value === null) return

  const focusable = [...panel.value.querySelectorAll<HTMLElement>(
    'a[href], button:not(:disabled), textarea:not(:disabled), input:not(:disabled), select:not(:disabled), [tabindex]:not([tabindex="-1"])',
  )].filter((node) => !node.closest('[hidden], [inert], details:not([open]) > :not(summary)'))

  if (focusable.length === 0) {
    event.preventDefault()
    panel.value.focus()
    return
  }

  const first = focusable[0]
  const last = focusable[focusable.length - 1]
  const active = document.activeElement

  if (event.shiftKey && (active === first || active === panel.value)) {
    event.preventDefault()
    last?.focus()
  }
  else if (!event.shiftKey && active === last) {
    event.preventDefault()
    first?.focus()
  }
}

watch(
  () => props.open,
  async (open) => {
    if (open) {
      opener = document.activeElement instanceof HTMLElement ? document.activeElement : null
      await nextTick()
      const target = panel.value?.querySelector<HTMLElement>('textarea, input, select')
      ;(target ?? panel.value)?.focus()
    } else {
      opener?.focus?.()
      opener = null
    }
  },
)
</script>

<template>
  <Transition name="drawer">
    <div v-if="open" class="drawer-layer" data-test="drawer">
      <div class="drawer-scrim" data-test="drawer-scrim" @click="emit('close')" />
      <aside
        :id="id"
        ref="panel"
        class="drawer g-float"
        :class="{ 'is-wide': wide }"
        role="dialog"
        aria-modal="true"
        :aria-label="title"
        tabindex="-1"
        @keydown.escape.stop="emit('close')"
        @keydown.tab="onTab"
      >
        <header class="drawer-head">
          <h2>{{ title }}</h2>
          <button class="ghost drawer-close" data-test="drawer-close" :aria-label="t('drawer.close')" @click="emit('close')">
            <Icon name="x" :size="16" />
          </button>
        </header>
        <div class="drawer-body"><slot /></div>
        <footer v-if="$slots.footer" class="drawer-foot"><slot name="footer" /></footer>
      </aside>
    </div>
  </Transition>
</template>

<style scoped>
.drawer-layer {
  position: absolute;
  inset: 0;
  z-index: var(--layer-overlay);
}

.drawer-scrim {
  position: absolute;
  inset: 0;
  background: var(--scrim);
}

.drawer {
  position: absolute;
  inset-block: var(--space-3);
  inset-inline: 0;
  margin-inline: auto;
  display: flex;
  flex-direction: column;
  inline-size: min(28rem, calc(100% - var(--space-5)));
  box-shadow: var(--shadow-5);
}

.drawer.is-wide {
  inline-size: min(40rem, calc(100% - var(--space-5)));
}

.drawer-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: var(--space-3);
  padding: var(--space-4) var(--space-4) var(--space-2) var(--space-5);
}

.drawer-head h2 {
  font-size: 1rem;
}

.drawer-body {
  flex: 1;
  min-block-size: 0;
  overflow: auto;
  padding: var(--space-2) var(--space-5) var(--space-4);
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: var(--space-4);
  align-content: start;
}

.drawer-foot {
  display: flex;
  align-items: center;
  gap: var(--space-2);
  padding: var(--space-3) var(--space-5) var(--space-4);
  border-block-start: 1px solid var(--glass-edge);
}

.drawer-enter-active,
.drawer-leave-active {
  transition: opacity var(--motion-base) var(--ease);
}

.drawer-enter-active .drawer,
.drawer-leave-active .drawer {
  transition: transform var(--motion-base) var(--ease);
}

.drawer-enter-from,
.drawer-leave-to {
  opacity: 0;
}

.drawer-enter-from .drawer,
.drawer-leave-to .drawer {
  transform: translateY(0.5rem);
}
</style>
