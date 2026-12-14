<script setup lang="ts">
import { computed, onMounted, onUnmounted, provide, ref, shallowRef } from 'vue'
import { TOPBAR_TOOLS } from './topbarTools'
import {
  ApiError,
  PartnerApi,
  summarizeQueue,
  type PartnerApiSurface,
  type ConsumerState,
  type QueueItem,
  type QueueSummary,
  type DesktopState,
  type PendingApproval,
  type AgentJobView,
} from './api'
import { resolveConnection } from './config'
import { t } from './i18n'
import { getSidecarDiagnostic, petSupported, retrySidecar, type SidecarDiagnostic } from './shellPrefs'
import { useRailOnlyMode } from './narrow'
import { isPageHidden } from './pageVisibility'
import { showToast } from './toast'
import { applyGlass, applyTheme, nextTheme, readGlass, readTheme, type Theme } from './theme'
import SideBar, { type NavItem } from './components/SideBar.vue'
import Dialog from './components/Dialog.vue'
import { setGearLabels } from './gears'
import StatusBar from './components/StatusBar.vue'
import ToastHost from './components/ToastHost.vue'
import TopBar from './components/TopBar.vue'
import MemoryView from './views/MemoryView.vue'
import SessionView from './views/SessionView.vue'
import ServicesView from './views/ServicesView.vue'
import SchedulesView from './views/SchedulesView.vue'
import SettingsView from './views/SettingsView.vue'
import { version } from '../package.json'

/**
 * The shell: top bar, body (sidebar + content), status bar. It owns exactly what the regions share — the
 * connection, the queue summary, the active view — and nothing else. Each view reads its own data; the shell
 * never caches a view's contents.
 */

const NAV = computed<NavItem[]>(() => [
  { key: 'session', label: t('nav.session'), testId: '会话', icon: 'chat' },
  // Right under the conversation: a timed task's output lands there.
  { key: 'schedules', label: t('nav.schedules'), testId: '定时', icon: 'clock' },
  { key: 'memory', label: t('nav.memory'), testId: '记忆', icon: 'memory' },
  // Only in a shell built with the pet: a distributed build compiles it out, and a tab for it would be empty.
  ...(petSupported() ? [{ key: 'pet', label: t('nav.pet'), testId: '桌宠', icon: 'pet' } as const] : []),
  { key: 'services', label: t('nav.services'), testId: '服务', icon: 'services' },
  // Skills, MCP and agent are categories of the settings page.
  { key: 'settings', label: t('nav.settings'), testId: '设置', icon: 'settings' },
])

/** How often the badge re-reads the queue: blocked work should not need a click to appear. */
const QUEUE_POLL_MS = 5000

/**
 * A tool call waiting for a human, shown here rather than inside a view: the answer is part of a turn that is
 * already parked, and a prompt that only exists on the session tab is a prompt nobody sees while they are
 * elsewhere.
 */
const APPROVAL_POLL_MS = 500

/** The top bar's slot for the page's own tools; the bar fills it, the page teleports into it. */
const topbarTools = ref<HTMLElement | null>(null)
provide(TOPBAR_TOOLS, topbarTools)

const approvals = ref<PendingApproval[]>([])
const desktop = ref<DesktopState | null>(null)
/**
 * The delegated job on screen, if any.
 *
 * <para>
 * Polled with the queue because it answers the same question — "is something working, and can I stop it". Kept
 * as the first running one rather than a list: the status bar has room for one line.
 * </para>
 */
const runningJob = ref<AgentJobView | null>(null)


/**
 * The gear menu and its default, for the composer's picker. Read from settings rather than fetched with the
 * summary: they only change when settings are saved.
 */
const gears = ref<string[]>([])
const defaultGear = ref('')
const active = ref('session')
/**
 * What the reader chose, not what is true.
 *
 * <para>
 * Kept apart from the measured `railOnly`: the effective state is derived from both, and the toggle button is
 * not offered at all when the window is too narrow for it to mean anything.
 * </para>
 */
const userWantsSidebar = ref(false)
const { railOnly, shellWidthRem } = useRailOnlyMode()
const sidebarCollapsed = computed(() => userWantsSidebar.value || railOnly.value)
const summary = ref<QueueSummary | null>(null)
/**
 * The queue behind the badge, and what the composer's list is drawn from.
 *
 * <para>
 * One read, two readings — the badge's counts and the composer's rows — so they cannot disagree.
 * </para>
 */
const queueItems = ref<QueueItem[]>([])
const consumer = ref<ConsumerState | null>(null)

/** The line the top bar shows in the middle. Only the session view sets it, to name the selected row. */
const context = ref('')
const connectionError = ref('')
const sidecarDiagnostic = ref<SidecarDiagnostic | null>(null)
const connecting = ref(false)
const endpoint = ref('')
const theme = ref<Theme>(readTheme())
const api = shallowRef<PartnerApiSurface | null>(null)

/**
 * The view currently on screen.
 *
 * <para>
 * One ref bound to whichever branch renders. The shell needs it for the shortcuts: Ctrl+K has to reach
 * <em>this</em> view's search box, and only the view knows whether it has one.
 * </para>
 */
interface ActiveView {
  refresh?: () => Promise<void>
  focusSearch?: () => void
  collapseInspector?: () => void
  /** True when the view holds edits that only its own Save button can commit. */
  hasUnsavedChanges?: () => boolean
}
const activeView = ref<ActiveView | null>(null)

/**
 * Switching views, with one thing asked first.
 *
 * <para>
 * The views are `v-if`, so leaving one destroys it. Saving is explicit, so switching tabs would silently throw
 * away a page of edits; the view is asked, and only asked when it has unsaved changes.
 * </para>
 *
 * <para>
 * Asked in the app's own dialog rather than `window.confirm`: a native modal blocks the webview, cannot be
 * styled to match either theme, and cannot be driven in a test — which is why every other destructive
 * decision here is already an in-page confirmation. This was the last one that was not.
 * </para>
 */
/** The view the reader is trying to reach while a confirmation is up. */
const pendingView = ref<string | null>(null)

function select(key: string) {
  if (key === active.value) {
    return
  }

  const leaving = activeView.value?.hasUnsavedChanges?.() === true
  if (leaving) {
    pendingView.value = key
    return
  }

  commitSelect(key)
}

function commitSelect(key: string) {
  active.value = key
  context.value = ''
  pendingView.value = null
}

function confirmLeave() {
  if (pendingView.value !== null) commitSelect(pendingView.value)
}

function cancelLeave() {
  pendingView.value = null
}

const connected = computed(() => api.value !== null)
const viewLabel = computed(() => NAV.value.find((item) => item.key === active.value)?.label ?? '')

let poller: ReturnType<typeof setInterval> | undefined
let approvalPoller: ReturnType<typeof setInterval> | undefined

/**
 * True once a refresh has failed and nothing has succeeded since.
 *
 * A failed read must change the answer without erasing it: the badge can say "unknown", but the stop button
 * must not disappear while the turn it controls is still running.
 */
const stale = ref(false)

async function refreshSummary() {
  if (!api.value) {
    return
  }

  try {
    const queue = await api.value.queue()
    summary.value = summarizeQueue(queue)
    queueItems.value = queue.items
    consumer.value = await api.value.consumer()
    approvals.value = (await api.value.approvals()).pending ?? []

    // Always fetched: it carries the approval gear the composer offers and the entities that turn an
    // approval's entityId into a window a human recognises. Both are read-only and in-memory.
    desktop.value = await api.value.desktop()
    stale.value = false
  } catch (failure) {
    // A count we no longer trust must not be shown: `summary = null` makes the badge read 队列 —. But an action
    // must not disappear because a read failed: the composer's interrupt button and queue list are derived from
    // `queueItems` / `consumer`, so those are kept. A control that disappears while the thing it controls is
    // still running is worse than one showing something slightly old. Pressing interrupt on a stale read is
    // harmless — `cancel` answers 404 and the composer reports 「已完成，无法取消」.
    if (failure instanceof ApiError && failure.status === 401) {
      connectionError.value = t('app.tokenInvalid')
    }
    else if (!(failure instanceof ApiError)) {
      try { sidecarDiagnostic.value = await getSidecarDiagnostic() } catch { /* Not running in the shell. */ }
      if (sidecarDiagnostic.value?.failures) {
        connectionError.value = t('app.cannotConnect')
        api.value = null
        if (poller !== undefined) clearInterval(poller)
        if (approvalPoller !== undefined) clearInterval(approvalPoller)
      }
    }

    stale.value = summary.value !== null
  }

  // A separate read, deliberately: an older API answers 404 here, and that must not mark the queue stale or
  // clear the badge. A failed job read keeps the last known job.
  await refreshJobs()
}

/**
 * The delegated job, on the same five-second cadence as the queue.
 *
 * Kept apart from `refreshSummary` because it is a different surface with a different failure: a build without
 * the jobs endpoint should leave the status bar quiet rather than flag the whole connection as stale.
 */
async function refreshJobs() {
  if (!api.value) {
    return
  }

  try {
    runningJob.value = (await api.value.agentJobs()).find((job) => job.status === 'running') ?? null
  } catch {
    // Keep what we last knew: the stop button is derived from it.
  }
}

/** Stops the running job. A 404 means it finished between two polls — nothing to stop, not an error. */
async function cancelJob(jobId: string) {
  if (!api.value) {
    return
  }

  try {
    if (!await api.value.cancelAgentJob(jobId)) {
      showToast(t('子任务已完成，无法取消'), 'error')
    }
  } catch (failure) {
    connectionError.value = String(failure)
  }

  await refreshJobs()
}

/** Answers a parked tool call. A failed answer is left on screen rather than swallowed: it is still waiting. */
async function answerApproval(approvalId: string, approved: boolean) {
  if (!api.value) {
    return
  }

  try {
    await api.value.answerApproval(approvalId, approved)
  } catch (failure) {
    connectionError.value = String(failure)
  }

  await refreshSummary()
}

/** The composer's gear choice, applied where the setting lives. */
async function setApprovalGear(gear: string) {
  if (!api.value) {
    return
  }

  try {
    await api.value.setApprovalGear(gear)
  } catch (failure) {
    connectionError.value = String(failure)
  }

  await refreshSummary()
}

/**
 * Re-reads the gear menu after a settings save, so the composer offers what was just stored. A failed read
 * keeps the last known list: emptying the picker would silently drop a gear the user can no longer select.
 */
async function refreshGears() {
  if (!api.value) {
    return
  }

  try {
    const settings = await api.value.settings()
    gears.value = settings.model.reasoningGears ?? []
    setGearLabels(settings.model.reasoningLabels)
    defaultGear.value = settings.model.reasoningEffort ?? ''
  } catch (failure) {
    connectionError.value = String(failure)
  }
}

/**
 * Keyboard shortcuts.
 *
 * <para>
 * Ctrl+K to search, the number row to switch view, Ctrl+B for the rail.
 * </para>
 *
 * <para>
 * The digits are inert while the caret is in a field: a shortcut that swallows half the characters of a message
 * is worse than no shortcut. Ctrl chords that are not ours are left alone, so Ctrl+Tab and Ctrl+W still belong
 * to the browser.
 * </para>
 *
 * <para>
 * The number row is read off `NAV`, never a list of its own: a fixed `['1'..'7']` claimed a seventh view that
 * does not exist and, in a build without the pet, a sixth that does not either — so two digits did nothing at
 * all while still looking like shortcuts. Deriving it means a digit either reaches a view or is not ours.
 * </para>
 */
const VIEW_KEYS = ['1', '2', '3', '4', '5', '6', '7', '8', '9'] as const

/** True when the keystroke is going into a field rather than into the app. */
function isTyping(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false
  if (target.isContentEditable) return true
  const tag = target.tagName
  return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT'
}

function onShortcut(event: KeyboardEvent) {
  if (event.ctrlKey || event.metaKey) {
    const key = event.key.toLowerCase()

    if (key === 'k') {
      // Only when there is something to focus: the chord is left alone unless we act on it, which is also what
      // keeps Ctrl+Tab and Ctrl+W the browser's.
      if (typeof activeView.value?.focusSearch !== 'function') return
      // Deliberately not gated on `isTyping`: taking the reader away from whatever they were typing *is* what
      // "search" means.
      event.preventDefault()
      activeView.value.focusSearch()
      return
    }

    if (key === 'b') {
      event.preventDefault()
      userWantsSidebar.value = !userWantsSidebar.value
      return
    }

    // Any other chord belongs to the browser or the OS.
    return
  }

  if (event.altKey || isTyping(event.target)) return

  if (event.key === 'Escape') {
    // Views without an inspector (the queue, settings) are left alone rather than having the key eaten.
    if (typeof activeView.value?.collapseInspector !== 'function') return
    activeView.value.collapseInspector()
    return
  }

  // `NAV` is shorter than the number row in every build, so a digit past the last view is simply not ours:
  // no `preventDefault`, and nothing happens.
  const index = VIEW_KEYS.indexOf(event.key as (typeof VIEW_KEYS)[number])
  const item = index >= 0 ? NAV.value[index] : undefined
  if (item === undefined) return

  event.preventDefault()
  select(item.key)
}

function cycleTheme() {
  setTheme(nextTheme(theme.value))
}

function setTheme(next: Theme) {
  theme.value = next
  applyTheme(next)
}

/**
 * Waits until the API answers. The shell shows the window before the sidecar has finished starting, so the
 * first reads can race a port that is not listening yet. 'unauthorized' is terminal — the token is rejected
 * and retrying cannot help; 'unavailable' retries until the deadline.
 */
async function waitForApi(client: PartnerApi): Promise<'ok' | 'unauthorized' | 'unavailable'> {
  const deadline = Date.now() + 15_000
  for (;;) {
    const state = await client.health()
    if (state !== 'unavailable') {
      return state
    }
    if (Date.now() > deadline) {
      return 'unavailable'
    }
    try { sidecarDiagnostic.value = await getSidecarDiagnostic() } catch { /* Browser or shell unavailable. */ }
    await new Promise((resolve) => setTimeout(resolve, 250))
  }
}

async function connect(): Promise<void> {
  if (connecting.value) return
  connecting.value = true
  try {


  const resolved = resolveConnection()
  if (!resolved.ok) {
    connectionError.value = resolved.reason
    return
  }

  endpoint.value = `http://127.0.0.1:${resolved.connection.port}`
  const client = new PartnerApi(resolved.connection)

  // The window can appear before the API is listening. Show a connecting state, then hand the client to the
  // views only once it answers — a 401 is terminal, a still-down port retries until the deadline.
  connectionError.value = t('app.connecting')
  const up = await waitForApi(client)
  if (up !== 'ok') {
    connectionError.value =
      up === 'unauthorized'
        ? t('app.tokenInvalid')
        : t('app.cannotConnect')
    return
  }

  connectionError.value = ''
  api.value = client

  await Promise.all([refreshSummary(), refreshGears()])
  // Two cadences: the badge can wait five seconds, a parked turn cannot.
  poller = setInterval(() => {
    if (isPageHidden()) return
    void refreshSummary()
  }, QUEUE_POLL_MS)

  approvalPoller = setInterval(() => {
    if (isPageHidden()) return
    if (approvals.value.length > 0) {
      void refreshSummary()
    }
  }, APPROVAL_POLL_MS)
  } finally {
    connecting.value = false
  }
}

async function retryConnection(): Promise<void> {
  try { await retrySidecar() } catch { /* A browser has no sidecar. */ }
  await connect()
}

onMounted(async () => {
  applyTheme(theme.value)
  applyGlass(readGlass())
  window.addEventListener('keydown', onShortcut)
  await connect()
})

onUnmounted(() => {
  window.removeEventListener('keydown', onShortcut)

  if (poller !== undefined) {
    clearInterval(poller)
  }

  if (approvalPoller !== undefined) {
    clearInterval(approvalPoller)
  }
})
</script>

<template>
  <div class="app">
    <div class="body">
      <SideBar
        :items="NAV"
        :active="active"
        :collapsed="sidebarCollapsed"
        :toggle-hidden="railOnly"
        :shell-width-rem="shellWidthRem"
        @select="select"
        @update:collapsed="userWantsSidebar = $event"
      />

      <div class="stage">
      <main class="content">
        <TopBar
          :view-label="viewLabel"
          :context="context"
          :summary="summary"
          :connected="connected"
          :connection-error="connectionError"
          :theme="theme"
          :show-project-link="active === 'session'"
          @cycle-theme="cycleTheme"
        />

        <template v-if="api">
          <SessionView
            v-if="active === 'session'"
            ref="activeView"
            :api="api"
            :summary="summary ?? undefined"
            :consumer="consumer ?? undefined"
            :approval="desktop?.approval ?? null"
            :approvals="approvals"
            :desktop="desktop"
            :gears="gears"
            :default-gear="defaultGear"
            :queue-items="queueItems"
            @approval="setApprovalGear"
            @answer="answerApproval"
            @changed="refreshSummary"
          />
          <MemoryView
            v-else-if="active === 'memory'"
            ref="activeView"
            :api="api"
            @changed="refreshSummary"
          />
          <SchedulesView
            v-else-if="active === 'schedules'"
            ref="activeView"
            :api="api"
            @changed="refreshSummary"
          />
          <ServicesView
            v-else-if="active === 'services'"
            ref="activeView"
            :api="api"
            @changed="refreshSummary"
            @navigate="select"
          />
          <SettingsView
            v-else-if="active === 'pet'"
            key="pet"
            ref="activeView"
            page="pet"
            :api="api"
            :theme="theme"
            @set-theme="setTheme"
            @saved="refreshGears"
            @changed="refreshSummary"
            @navigate="select"
          />
          <SettingsView
            v-else
            key="settings"
            ref="activeView"
            :api="api"
            :theme="theme"
            @set-theme="setTheme"
            @saved="refreshGears"
            @changed="refreshSummary"
            @navigate="select"
          />
        </template>

        <div
          v-else
          class="error empty g-connect"
          :class="{ 'is-connecting': connecting }"
          data-test="connection-error"
        >
          <p>
            <span v-if="connecting" class="g-connection-spinner" aria-hidden="true" />
            {{ connectionError }}
          </p>
          <template v-if="sidecarDiagnostic?.failures">
            <p>{{ sidecarDiagnostic.error }}</p>
            <p>{{ t('app.sidecarFailures') }}: {{ sidecarDiagnostic.failures }} · {{ t('app.sidecarExitCode') }}: {{ sidecarDiagnostic.exitCode ?? '—' }}</p>
            <p>{{ t('app.sidecarLog') }}: {{ sidecarDiagnostic.logPath ?? '—' }}</p>
          </template>
          <button v-if="!connecting" type="button" @click="retryConnection">{{ t('app.retry') }}</button>
        </div>
      </main>

      <StatusBar
        :connected="connected"
        :connection-error="connectionError"
        :endpoint="endpoint"
        :consumer="consumer"
        :stale="stale"
        :version="`v${version}`"
        :job="runningJob"
        @cancel-job="cancelJob"
      />
      </div>
    </div>

    <!--
      The one question the shell asks before it destroys a view's edits. A modal, because the answer decides
      whether the page under it survives, and a bar would let the reader click straight past it.
    -->
    <Dialog :open="pendingView !== null" :title="t('app.unsavedTitle')" @close="cancelLeave">
      <p class="leave-note" data-test="unsaved-leave">{{ t('app.unsavedLeave') }}</p>
      <template #footer>
        <button class="ghost" type="button" data-test="unsaved-leave-cancel" @click="cancelLeave">{{ t('app.unsavedStay') }}</button>
        <button class="primary danger" type="button" data-test="unsaved-leave-confirm" @click="confirmLeave">{{ t('app.unsavedDiscard') }}</button>
      </template>
    </Dialog>

    <ToastHost />
  </div>
</template>

<style scoped>
/* The question itself: one sentence at reading size, with the air a modal can afford. */
.leave-note {
  margin: 0;
  font-size: var(--fs-prose);
  line-height: var(--lh-prose);
}
</style>
