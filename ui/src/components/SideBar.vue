<script setup lang="ts">
import { computed, nextTick, ref, useId, watch } from 'vue'
import type { IconName } from '../icons'
import { remSize } from '../narrow'
import { isActivationKey, rovingTarget } from '../rovingFocus'
import { t } from '../i18n'
import Icon from './Icon.vue'
import logo from '../../../src-tauri/icons/64x64.png'

export interface NavItem {
  key: string
  label: string
  /** Stable hook for tests and automation; the label changes with the language. */
  testId?: string
  /** A name from the icon set, not a character: an unknown name is a type error, and an unknown character
   *  is a blank square that reaches a reader. */
  icon: IconName
}

const props = defineProps<{
  items: NavItem[]
  active: string
  collapsed: boolean
  /** The window is too narrow for the sidebar to open at all, so the toggle is not offered. */
  toggleHidden?: boolean | undefined
  shellWidthRem?: number | null
}>()

const emit = defineEmits<{
  select: [key: string]
  'update:collapsed': [value: boolean]
}>()

const sidebarId = useId()
const minWidth = 10
const preferredWidth = ref(15)
const maxWidth = computed(() => Math.max(minWidth, Math.min(24, (props.shellWidthRem ?? Infinity) * 0.3)))
const width = computed(() => clampWidth(preferredWidth.value))
let drag: { pointerId: number; startX: number; startWidth: number; pixelsPerRem: number } | null = null

watch(() => props.collapsed, () => { drag = null })

function clampWidth(value: number): number {
  return Math.min(Math.max(value, minWidth), maxWidth.value)
}

function startResize(event: PointerEvent): void {
  if (event.button !== 0 || drag !== null) return
  const edge = event.currentTarget as HTMLElement
  edge.setPointerCapture(event.pointerId)
  drag = { pointerId: event.pointerId, startX: event.clientX, startWidth: width.value, pixelsPerRem: remSize() }
}

function resize(event: PointerEvent): void {
  if (drag === null || drag.pointerId !== event.pointerId) return
  preferredWidth.value = clampWidth(drag.startWidth + (event.clientX - drag.startX) / drag.pixelsPerRem)
}

function finishResize(event: PointerEvent): void {
  if (drag?.pointerId === event.pointerId) drag = null
}

function resizeWithKeyboard(event: KeyboardEvent): void {
  if (event.altKey || event.ctrlKey || event.metaKey) return

  let nextWidth: number
  switch (event.key) {
    case 'ArrowLeft':
      nextWidth = width.value - 0.5
      break
    case 'ArrowRight':
      nextWidth = width.value + 0.5
      break
    case 'Home':
      nextWidth = minWidth
      break
    case 'End':
      nextWidth = maxWidth.value
      break
    default:
      return
  }

  preferredWidth.value = clampWidth(nextWidth)
  event.preventDefault()
}

/**
 * One tab stop, arrows to move.
 *
 * <para>
 * Horizontal, and **wrapping**: a rail has no "below", so Right from the last view landing on the first is what
 * every tab bar does, and a reader who overshoots a six-item rail should come back round rather than stop.
 * </para>
 */
const focusIndex = ref(0)
const listElement = ref<HTMLElement | null>(null)

function onKeydown(event: KeyboardEvent, index: number) {
  const target = rovingTarget(index, props.items.length, event.key, { axis: 'horizontal' })
  if (target === null) {
    if (isActivationKey(event.key)) {
      event.preventDefault()
      choose(index)
    }
    return
  }

  event.preventDefault()
  focusIndex.value = target
  void nextTick(() => {
    listElement.value?.querySelectorAll<HTMLElement>('[data-row]')[target]?.focus()
  })
}

function choose(index: number): void {
  const item = props.items[index]
  if (item === undefined) return
  focusIndex.value = index
  emit('select', item.key)
}
</script>

<template>
  <nav
    :id="sidebarId"
    class="sidebar g-glass"
    :class="{ 'is-collapsed': collapsed }"
    :style="{ inlineSize: collapsed ? undefined : `${width}rem` }"
    data-test="sidebar"
    :aria-label="t('nav.main')"
  >
    <div class="brand">
      <button
        v-if="toggleHidden !== true"
        class="ghost brand-toggle"
        type="button"
        data-test="sidebar-toggle"
        :aria-label="collapsed ? t('nav.expand') : t('nav.collapse')"
        :title="t('{t}（Ctrl+B）', { t: collapsed ? t('nav.expand') : t('nav.collapse') })"
        @click="emit('update:collapsed', !collapsed)"
      >
        <img :src="logo" class="brand-logo" alt="" />
      </button>
      <img v-else :src="logo" class="brand-logo" alt="" />
      <span class="brand-name" aria-hidden="true">Partner</span>
    </div>

    <ul ref="listElement" class="nav" role="list" :aria-label="t('nav.views')">
      <li
        v-for="(item, index) in items"
        :key="item.key"
      >
        <!--
          A link, not a `<li>` with a click handler. A row that navigates is a link to assistive technology, and
          the difference is not cosmetic: a plain list item is announced as static text, so nothing tells a
          screen-reader reader that it can be activated, and `aria-current="page"` is what says which view they
          are on. The href is a real fragment, so it also survives being opened in a new window.
        -->
        <a
          class="nav-link"
          :class="{ active: item.key === active }"
          :href="`#${item.key}`"
          :data-test="`tab-${item.testId ?? item.label}`"
          :data-row="index"
          :title="item.label"
          :tabindex="index === focusIndex ? 0 : -1"
          :aria-current="item.key === active ? 'page' : undefined"
          @click.prevent="choose(index)"
          @focus="focusIndex = index"
          @keydown="onKeydown($event, index)"
        >
          <span class="icon"><Icon :name="item.icon" :size="18" /></span>
          <span class="nav-label">{{ item.label }}</span>
        </a>
      </li>
    </ul>

    <div
      v-if="!collapsed"
      class="resize-edge"
      role="separator"
      tabindex="0"
      aria-orientation="vertical"
      :aria-label="t('nav.resize')"
      :aria-controls="sidebarId"
      :aria-valuemin="minWidth"
      :aria-valuemax="maxWidth"
      :aria-valuenow="width"
      @pointerdown="startResize"
      @pointermove="resize"
      @pointerup="finishResize"
      @pointercancel="finishResize"
      @lostpointercapture="finishResize"
      @keydown="resizeWithKeyboard"
    />
  </nav>
</template>

<style scoped>
.sidebar {
  position: relative;
  display: flex;
  flex-direction: column;
  gap: var(--space-4);
  margin: var(--space-3) 0 var(--space-3) var(--space-3);
  padding: var(--space-4) var(--space-3);
  min-inline-size: 0;
  min-block-size: 0;
  border-radius: var(--radius-md);
  box-shadow: var(--shadow-1);
  z-index: var(--layer-sidebar);
}

.brand {
  display: flex;
  align-items: center;
  gap: var(--space-3);
  padding-inline: var(--space-2);
  white-space: nowrap;
  overflow: hidden;
}

.brand-toggle {
  flex: none;
  background: var(--surface-2);
  inline-size: 2.25rem;
  min-block-size: 2.25rem;
  padding: 0;
  border-radius: var(--radius-sm);
}

.brand-logo {
  display: block;
  flex: none;
  inline-size: 1.75rem;
  block-size: 1.75rem;
  border-radius: var(--radius-sm);
  object-fit: contain;
}

.brand-name {
  font-weight: 600;
  letter-spacing: 0.01em;
}

.nav {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: var(--space-1);
}

.nav > li {
  display: flex;
  min-inline-size: 0;
}

/* The row itself is the link, so the whole hit target navigates rather than only the text inside it. */
.nav-link {
  display: flex;
  align-items: center;
  gap: var(--space-3);
  flex: 1;
  min-inline-size: 0;
  min-block-size: 2.5rem;
  padding: 0 var(--space-3);
  border-radius: var(--radius-sm);
  color: var(--text-2);
  text-decoration: none;
  /* A row the reader cannot name is not navigable by sight, and the rail is six rows tall. */
  white-space: nowrap;
  overflow: hidden;
  cursor: pointer;
}

.nav-link:hover {
  background: var(--surface-2);
  color: var(--text);
}

/* Selection is a soft filled pill: the page you are on, not a bar pointing at it. */
.nav-link.active {
  background: var(--selected);
  color: var(--accent-text);
  font-weight: 500;
  box-shadow: inset 2px 0 0 var(--accent);
}

.icon {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  inline-size: 1.35em;
  /* A fixed box, so the labels of six rows share a left edge whether the icon is a page or a plug. */
  flex: none;
}

.nav-label {
  overflow: hidden;
  text-overflow: ellipsis;
}

.resize-edge {
  position: absolute;
  inset-block: var(--space-2);
  inset-inline-end: -0.375rem;
  inline-size: 0.75rem;
  cursor: col-resize;
  touch-action: none;
  user-select: none;
}

@media (pointer: coarse) {
  .resize-edge {
    inset-inline-end: -0.75rem;
    inline-size: 1.5rem;
  }
}

.sidebar.is-collapsed {
  inline-size: var(--rail);
  padding-inline: var(--space-2);
  align-items: center;
}

.sidebar.is-collapsed .brand-name,
.sidebar.is-collapsed .nav-label {
  display: none;
}

.sidebar.is-collapsed .brand {
  padding-inline: 0;
}

.sidebar.is-collapsed .nav {
  inline-size: 100%;
}

.sidebar.is-collapsed .nav-link {
  justify-content: center;
  padding-inline: 0;
}
</style>
