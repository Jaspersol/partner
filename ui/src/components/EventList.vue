<script setup lang="ts">
import { t } from '../i18n'
import { computed, nextTick, reactive, ref, watch } from 'vue'
import type { SessionItem } from '../api'
import { clampIndex, isActivationKey, normalizeKey, rovingTarget } from '../rovingFocus'
import { sessionKindLabel, sourceHasChip, sourceLabel } from '../sessionKind'
import { showToast } from '../toast'
import Icon from './Icon.vue'
import MarkdownBody from './MarkdownBody.vue'
import RecallCard from './RecallCard.vue'
import ToolCard from './ToolCard.vue'
import ThinkingRow from './ThinkingRow.vue'

const props = defineProps<{
  items: SessionItem[]
  /** Unfiltered events provide the evidence for receipt uniqueness and the current tool batch. */
  correlationItems?: SessionItem[] | undefined
  selectedSeq: number | null
  searchMatch?: SessionItem | undefined
  /**
   * The first seq of the latest conversation, from `conversation.latestFromSeq`. Delete is offered only for
   * rows at or after it: deleting anything earlier would leave newer history answering a question that no
   * longer exists, which is what withdrawing is for.
   */
  latestFromSeq?: number | null | undefined
  /** True while a withdrawal is pending. Nothing may be deleted until it is cancelled or made final. */
  withdrawn?: boolean | undefined
  /** True while a turn is running: the server refuses history changes then, so the buttons are not offered. */
  busy?: boolean | undefined
  /**
   * True while the newest turn is not over: a run, a queued message, a sub-agent at work. It only holds the fold
   * back; `busy` is the narrower fact the server's history rules are about.
   */
  active?: boolean | undefined
}>()
const emit = defineEmits<{
  select: [seq: number]
  /** Deletes the latest conversation as a whole — permanent, so the view asks twice. */
  remove: [seq: number]
  /** Hides this conversation and everything after it. Reversible, so one press is enough. */
  withdraw: [seq: number]
  /** Puts a removed message back in the composer. Only fired for the reader's own messages. */
  restore: [seq: number]
}>()

function localTime(at: string): string {
  const date = new Date(at)
  if (Number.isNaN(date.getTime())) return ''
  return `${String(date.getHours()).padStart(2, '0')}:${String(date.getMinutes()).padStart(2, '0')}`
}

/**
 * One rendered line: a conversation event, a tool call with its result folded in, a stretch of thinking, or
 * the memory a turn was handed.
 */
type Row =
  | { kind: 'event'; item: SessionItem; selectable: boolean }
  | { kind: 'tool'; seq: number; resultSeq?: number; name: string; args: string; status: 'running' | 'ok' | 'failed' | 'denied' | 'not_started' | 'unconfirmed' | 'timeout'; result: string | null }
  | { kind: 'thinking'; item: SessionItem; key: string; body: string; running: boolean; since: string | null }
  | { kind: 'recall'; seq: number; body: string }
  | { kind: 'fold'; key: string; open: boolean; label: string }

/** A tool call and its result, already paired. */
type ToolRow = Extract<Row, { kind: 'tool' }>
const isFileTool = (name: string) => ['file_list', 'file_read', 'file_write', 'file_edit'].includes(name)
const isFileMutation = (name: string) => name === 'file_write' || name === 'file_edit'

function writeReceipt(item: SessionItem): { status: ToolRow['status']; path: string | null } {
  try {
    const receipt: unknown = JSON.parse(item.body)
    if (!receipt || typeof receipt !== 'object' || Array.isArray(receipt)) throw new Error('invalid receipt')
    const value = receipt as Record<string, unknown>
    const path = typeof value.path === 'string' ? value.path : null
    if (value.status === 'success' && item.meta?.ok === 'true' && (value.approval === 'approved' || value.approval === 'not_requested') && path?.trim()) return { status: 'ok', path }
    if (item.meta?.ok === 'false') {
      if (value.status === 'failed') return { status: 'failed', path }
      if (value.status === 'denied') return { status: 'denied', path }
      if (value.status === 'not_started') return { status: 'not_started', path }
    }
    return { status: 'unconfirmed', path }
  } catch {
    return { status: 'unconfirmed', path: null }
  }
}


/** Only the tool receipt determines the outcome; a timeout does not establish that a side effect failed. */
function receiptStatus(item: SessionItem): ToolRow['status'] {
  if (isFileMutation(item.meta?.name ?? '')) return writeReceipt(item).status
  if (item.meta?.ok === 'true') return 'ok'
  if (item.meta?.ok !== 'false') return 'unconfirmed'
  if (item.body.startsWith('timeout after ') && item.body.includes('; status unconfirmed')) return 'timeout'
  if (item.body.startsWith('canceled; status unconfirmed') || item.body.startsWith('canceled before completion; status unconfirmed')) return 'unconfirmed'
  return 'failed'
}

/**
 * Folds the log into rows: pairs each tool call with its result, and keeps a result whose call is missing.
 *
 * The pairing key is the call id the runner writes into both events' meta. A result whose call is missing (a
 * partial removal, an older log) still renders, so nothing disappears silently.
 *
 * Built immutably: a completed card replaces the entry at that position, so nothing is written after the fact.
 * Mutating a row object would break any in-place renderer (memoised card, virtual list, diff), since the row
 * and its card would be the same object and a change could not be observed.
 */
const allRows = computed<Row[]>(() => {
  const out: Row[] = []
  const openCallAt = new Map<string, number>()
  // A reused or empty ID cannot identify a particular file operation, even when names match.
  const callCounts = new Map<string, number>()
  const resultCounts = new Map<string, number>()
  const evidence = props.correlationItems ?? props.items
  for (const item of evidence) {
    const id = item.meta?.id
    if (!id || !id.trim()) continue
    const counts = item.kind === 'ToolCall' ? callCounts : item.kind === 'ToolResult' ? resultCounts : null
    if (counts) counts.set(id, (counts.get(id) ?? 0) + 1)
  }
  // Only the trailing tool batch can be in flight in the current running turn.
  let trailingTools = evidence.length
  while (trailingTools > 0 && ['ToolCall', 'ToolResult'].includes(evidence[trailingTools - 1]!.kind)) trailingTools--
  const trailingSeqs = new Set(evidence.slice(trailingTools).map((item) => item.seq))
 
  for (const item of props.items) {
    if (item.kind === 'ToolCall') {
      out.push({
        kind: 'tool',
        seq: item.seq,
        name: item.meta?.name ?? item.body,
        args: isFileMutation(item.meta?.name ?? item.body) ? '{}' : (item.meta?.args ?? '{}'),
        status: isFileTool(item.meta?.name ?? item.body)
          ? (props.busy && trailingSeqs.has(item.seq) && !!item.meta?.id?.trim() && callCounts.get(item.meta.id) === 1 && !resultCounts.has(item.meta.id) ? 'running' : 'unconfirmed')
          : 'running',
        result: null,
      })

      const id = item.meta?.id
      if (id && id.trim()) {
        openCallAt.set(id, out.length - 1)
      }

      continue
    }

    if (item.kind === 'ToolResult') {
      const id = item.meta?.id
      const at = id && id.trim() ? openCallAt.get(id) : undefined
      const call = at === undefined ? undefined : out[at] as ToolRow
      const fileInvolved = isFileTool(call?.name ?? '') || isFileTool(item.meta?.name ?? '')
      const matches = !fileInvolved || (id !== undefined && callCounts.get(id) === 1 && resultCounts.get(id) === 1 && item.meta?.name === call?.name)

      if (id && at !== undefined && matches) {
        const receipt = isFileMutation(call!.name) ? writeReceipt(item) : null
        out[at] = {
          kind: 'tool',
          seq: (out[at] as ToolRow).seq,
          resultSeq: item.seq,
          name: (out[at] as ToolRow).name,
          args: receipt?.path ? JSON.stringify({ path: receipt.path }) : (out[at] as ToolRow).args,
          status: receipt?.status ?? receiptStatus(item),
          result: item.body,
        }
        openCallAt.delete(id)
        continue
      }

      // An orphan result: shown on its own rather than dropped.
      out.push({
        kind: 'tool',
        seq: item.seq,
        name: item.meta?.name ?? 'tool',
        args: '{}',
        status: isFileTool(item.meta?.name ?? '') && receiptStatus(item) === 'ok' ? 'unconfirmed' : receiptStatus(item),
        result: item.body,
      })
      continue
    }

    // Reasoning is its own row: it is a different kind of thing from the answer. Both the logged event and the
    // live placeholder land here.
    if (item.kind === 'Thinking' || item.kind === 'ThinkingStreaming') {
      out.push({
        kind: 'thinking',
        item,
        // A live row has no seq of its own, so it is keyed by what it is rather than by where it sits.
        key: item.streaming === true ? 'thinking-streaming' : `thinking-${item.seq}`,
        // The live row's text lives in `reasoning`; a logged one carries it in the body like every other event.
        // A finished row has no clock: the duration only means something while the model is still thinking.
        body: item.streaming === true ? (item.reasoning ?? item.body) : item.body,
        running: item.streaming === true,
        since: item.streaming === true ? (item.reasoningSince ?? item.at) : null,
      })
      continue
    }

    // A block the hook injected and labelled is shown as the thing it is, not as system text: the label is what
    // the writer said it was (recall, skills), and the body is that block's prompt.
    if (item.kind === 'System' && item.meta?.label === 'recall') {
      out.push({ kind: 'recall', seq: item.seq, body: item.body })
      continue
    }

    // The streaming placeholder is not in the log yet, so it has no seq to select and nothing to edit.
    out.push({ kind: 'event', item, selectable: item.streaming !== true })
  }

  return out
})

function foldLabel(group: Row[]): string {
  const count = (test: (row: Row) => boolean) => group.filter(test).length
  const parts = [
    [t('思考'), count((row) => row.kind === 'thinking')],
    [t('召回'), count((row) => row.kind === 'recall')],
    [t('工具调用'), count((row) => row.kind === 'tool')],
    [t('中间输出'), count((row) => row.kind === 'event')],
  ] as const
  const said = parts.filter(([, n]) => n > 0).map(([name, n]) => (name === t('思考') || name === t('召回') ? name : `${name} ${n}`))
  return said.join(' · ')
}

/** Which fold groups the reader opened. A completed turn starts folded; opening one is remembered by its key. */
const opened = reactive(new Set<string>())

function toggleFold(key: string): void {
  if (opened.has(key)) opened.delete(key)
  else opened.add(key)
}

function isUserRow(row: Row | undefined): boolean {
  return row !== undefined && row.kind === 'event' && row.item.kind === 'User'
}

function isAssistantRow(row: Row | undefined): boolean {
  return row !== undefined && row.kind === 'event' && row.item.kind === 'Assistant'
}

/**
 * The list as drawn: every finished turn folded to the question and the last thing said.
 *
 * <para>
 * A turn is a message from the reader and everything up to the next one. That is more than one run of the model
 * when work is handed to a sub-agent: the main agent answers 「已交给 …」, the sub-agent works, its report comes
 * back, and the main agent answers again. To the reader that is one piece of work with one answer, so everything
 * between the message and the *last* assistant text — thinking, recall, tool calls, the earlier replies — is one
 * group, drawn as a header row until opened.
 * </para>
 *
 * <para>
 * The newest turn is left alone while anything is still going on (`active`: a run in progress, a queued
 * message, a sub-agent working, or the moment after one finished while its report is on its way). Folding it
 * earlier would hide the process under someone who is watching it, and would fold over an answer that is about
 * to be followed by another. A turn that never reached an answer (a failure) is not folded at all: what
 * happened before the failure is the evidence for it.
 * </para>
 */
const drawn = computed(() => {
  const source = allRows.value
  if (props.searchMatch !== undefined) return { rows: source, inside: [] }

  const out: Row[] = []
  const inside: boolean[] = []

  const emit = (row: Row, folded = false) => {
    out.push(row)
    inside.push(folded)
  }

  // Where each turn starts: at the reader's message, or at the top for rows that come before any.
  const starts = [0]
  source.forEach((row, at) => {
    if (at > 0 && isUserRow(row)) starts.push(at)
  })

  starts.forEach((start, n) => {
    const end = starts[n + 1] ?? source.length
    const newest = end === source.length
    const bodyFrom = isUserRow(source[start]) ? start + 1 : start

    let last = -1
    for (let at = end - 1; at >= bodyFrom; at--) {
      if (isAssistantRow(source[at])) {
        last = at
        break
      }
    }

    const hold = newest && (props.active === true || props.busy === true)
    const folding = last > bodyFrom && !hold && (source[last] as Extract<Row, { kind: 'event' }>).item.streaming !== true

    for (let at = start; at < (folding ? bodyFrom : end); at++) emit(source[at] as Row)
    if (!folding) return

    const group = source.slice(bodyFrom, last)
    const key = `fold-${rowKey(group[0] as Row)}`
    const open = opened.has(key)
    emit({ kind: 'fold', key, open, label: foldLabel(group) })
    if (open) for (const row of group) emit(row, true)
    for (let at = last; at < end; at++) emit(source[at] as Row)
  })

  return { rows: out, inside }
})

const rows = computed(() => drawn.value.rows)

function isSearchMatch(row: Row): boolean {
  const match = props.searchMatch
  if (match === undefined) return false
  switch (row.kind) {
    case 'event':
    case 'thinking':
      return row.item === match
    case 'recall':
      return row.seq === match.seq
    case 'tool':
      return row.seq === match.seq || row.resultSeq === match.seq
    case 'fold':
      return false
  }
}

/**
 * Which side of the conversation a row sits on, and whether it opens a run.
 *
 * <para>
 * The reader's own messages are on the right and the assistant's whole turn — its thinking, its tool calls and its
 * answer — is on the left; everything else the log carries (system lines, schedule triggers, summaries, kinds this
 * list has never heard of) is a centred note, because none of it is anybody speaking. Position is the first
 * channel for "who said this"; the role word stays in the row for a screen reader.
 * </para>
 *
 * <para>
 * `first` is true when the side changes from the row above (a note always starts a run). It is what puts a gap
 * between speakers and gives only the first row of an assistant run its avatar. It is computed here and applied
 * with `data-first`, so a row is still exactly one `<li>` and the markup the tests read does not move.
 * </para>
 */
type Side = 'left' | 'right' | 'center'

function sideOf(row: Row): Side {
  if (row.kind !== 'event') return 'left'
  if (row.item.kind === 'User') return 'right'
  if (row.item.kind === 'Assistant') return 'left'
  return 'center'
}

const layout = computed(() =>
  rows.value.map((row, at) => {
    const side = sideOf(row)
    const before = at > 0 ? sideOf(rows.value[at - 1] as Row) : null
    return { side, first: side === 'center' || before !== side }
  }),
)

/** The row's role as a word: who is speaking. */
function roleWord(row: Row): string {
  if (row.kind === 'tool') return t('工具')
  if (row.kind === 'thinking') return t('思考')
  if (row.kind === 'recall') return t('记忆召回')
  if (row.kind === 'fold') return t('过程')
  return sessionKindLabel(row.item.kind)
}

/**
 * The identity of a row, for `v-for` and for the scroll anchor.
 *
 * <para>
 * Three of the four kinds are folded views over log events and carry no `item`; asking them for `item.seq` is
 * the kind of template expression that only works until a fourth kind is added. One function instead, so the
 * key and the anchor cannot disagree.
 * </para>
 */
function rowKey(row: Row): string {
  switch (row.kind) {
    case 'tool':
      return `tool-${row.seq}`
    case 'thinking':
      return row.key
    case 'recall':
      return `recall-${row.seq}`
    case 'fold':
      return row.key
    default:
      return row.item.streaming === true ? 'streaming' : String(row.item.seq)
  }
}

/** The wire kind, or the folded view's name for rows that stand in for several events. */
function rowKind(row: Row): string {
  if (row.kind === 'event') return row.item.kind
  return row.kind === 'tool' ? 'Tool' : row.kind === 'thinking' ? 'Thinking' : row.kind === 'fold' ? 'Fold' : 'System'
}

const NOTE_FOLD_CHARS = 140

function isLongNote(body: string): boolean {
  return body.length > NOTE_FOLD_CHARS || body.trim().includes('\n')
}

function noteTitle(body: string): string {
  const first = body.split('\n').map((line) => line.trim()).find((line) => line !== '') ?? ''
  return first.length > 60 ? `${first.slice(0, 60)}…` : first
}

async function copy(row: Row): Promise<void> {
  if (row.kind !== 'event') return
  try {
    await navigator.clipboard.writeText(row.item.body)
    showToast(t('已复制'))
  } catch {
    showToast(t('复制失败'), 'error')
  }
}

/**
 * Only the reader's own typed messages can be put back in the box. An assistant reply restored there would be
 * sent as the human's words, and a scheduled task's text is not theirs to resend either.
 */
function restorable(item: SessionItem): boolean {
  return item.kind === 'User' && item.source.toLowerCase() === 'text' && item.streaming !== true
}

/**
 * Whether this row may be deleted.
 *
 * <para>
 * Delete takes the whole latest conversation, so it is offered only for rows inside it. It is refused by the
 * server while a withdrawal is pending (the hidden lines would have to be purged first) and while a turn is
 * running (the turn would keep writing into the range being removed), so the button is not offered then either.
 * </para>
 */
function deletable(item: SessionItem): boolean {
  if (item.streaming === true || props.busy === true || props.withdrawn === true) return false
  const latest = props.latestFromSeq
  return latest !== null && latest !== undefined && item.seq >= latest
}

/** Inline two-step confirmation: a native dialog would block the webview and cannot be driven in tests. */
const armed = ref<{ seq: number } | null>(null)

/**
 * Selecting a row does two things, and they are not the same thing.
 *
 * <para>
 * `focusIndex` moves with the selection so that tabbing onward continues from where the reader is, rather than
 * from wherever the keyboard happened to be. With one tab stop for the whole list those two can genuinely
 * differ, so they are said out loud here instead of happening to coincide.
 * </para>
 */
function onSelect(seq: number, index: number): void {
  focusIndex.value = index
  emit('select', seq)
}

/** Deletes the row's conversation: arming on the first press, the emit on the second. */
function act(row: Row) {
  // Nothing to remove by sequence from a card or a stretch of thinking: those are folded views over events,
  // and a reader who wants one gone removes the conversation behind it from its own row.
  if (row.kind !== 'event' || !deletable(row.item)) {
    return
  }

  const seq = row.item.seq

  // Arming is per row: a second press on the *same* item is the confirmation, and a press on another item is
  // not — otherwise the arm would move and the reader would confirm a row they had not armed.
  if (armed.value?.seq !== seq) {
    armed.value = { seq }
    return
  }

  armed.value = null
  emit('remove', seq)
}

/**
 * Withdraws from this row's conversation. One press: it hides the range and can be taken back until the next
 * message is sent, so a confirmation step would only slow down an action the reader can undo.
 */
function withdraw(row: Row) {
  if (row.kind !== 'event') {
    return
  }

  armed.value = null
  emit('withdraw', row.item.seq)
}

/** Backs out of an armed delete without doing it. */
function cancelArm() {
  armed.value = null
}

/**
 * Which row the keyboard is on.
 *
 * <para>
 * One index rather than one `tabindex` per row: a keyboard reader would otherwise press Tab once per event to
 * get past the conversation, on a list that grows while they read. The list is a single tab stop and the
 * arrows move within it.
 * </para>
 */
const focusIndex = ref(0)

/** Follow the list as it grows: one new event must not drop the reader back at the top of the history. */
watch(rows, (list) => {
  focusIndex.value = clampIndex(focusIndex.value, list.length)
})

function onListKeydown(event: KeyboardEvent, index: number) {
  // Escape first: it is the key a keyboard reader reaches for when a delete is armed, and it must not be eaten
  // by the arrow handling below — or by the row's own activation keys.
  if (normalizeKey(event.key) === 'escape' && armed.value !== null) {
    event.stopPropagation()
    cancelArm()
    return
  }

  const target = rovingTarget(index, rows.value.length, event.key)
  if (target === null) {
    // Enter and Space activate the row. They are handled here rather than as two more template bindings so
    // that every key this row answers lives in one readable place — and so that `Space` does not also scroll
    // the list, which is the default action a row otherwise gets.
    if (isActivationKey(event.key)) {
      event.preventDefault()
      const seq = rowSeq(index)
      if (seq !== null) onSelect(seq, index)
    }
    return
  }

  event.preventDefault()
  focusIndex.value = target

  // Move the focus, not just the tab stop: an arrow key that only moves the ring leaves a keyboard reader
  // pressing arrows with no way to tell whether anything happened.
  void nextTick(() => {
    const list = listElement.value
    list?.querySelectorAll<HTMLElement>('[data-row]')[target]?.focus()
  })
}

const listElement = ref<HTMLElement | null>(null)

/** The log sequence number a rendered row stands for, or null for a row that is not a selectable event. */
function rowSeq(index: number): number | null {
  const row = rows.value[index]
  return row?.kind === 'event' && row.selectable ? row.item.seq : null
}
</script>

<template>
  <!--
    A conversation, not a log. Left is the assistant's turn (thinking, tool calls, answer), right is the reader,
    and the few things nobody is saying — system lines, schedule triggers, summaries — are centred notes.

    <para>
    Every event is still exactly one `<li>`, with `data-kind` carrying the wire value: the sides are CSS
    (`data-side`), the run gaps are CSS (`data-first`), and nothing is re-nested. That is what keeps the keyboard
    model (one tab stop, arrows move) and every test that reads rows as they are.
    </para>

    <para>
    `role="list"`, not `role="listbox"`: a tool card and a stretch of reasoning are part of the conversation but
    are not things one *selects*, and a listbox may only contain options.
    </para>
  -->
  <ul
    ref="listElement"
    class="event-list"
    role="list"
    :aria-label="t('会话事件')"
    data-test="session-list"
  >
    <li
      v-for="(row, index) in rows"
      :key="rowKey(row)"
      :class="{
        selected: row.kind === 'event' && row.item.seq === selectedSeq,
        streaming: row.kind === 'event' && row.item.streaming === true,
        // The toolbar stays up while a confirmation is armed. It appears on hover, and a confirmation that
        // vanishes the moment the pointer wanders off is worse than none: the reader would have to hunt for the
        // button again to finish what they started.
        'is-armed': row.kind === 'event' && armed?.seq === row.item.seq,
      }"
      :data-kind="rowKind(row)"
      :data-side="layout[index]?.side"
      :data-first="layout[index]?.first ? 'true' : 'false'"
      :data-folded="drawn.inside[index] ? 'true' : undefined"
      :data-chat-anchor-key="row.kind === 'event' ? `event-${rowKey(row)}` : rowKey(row)"
      :data-search-current="isSearchMatch(row) ? 'true' : undefined"
      :data-row="index"
      :tabindex="row.kind === 'event' && row.selectable && index === focusIndex ? 0 : -1"
      :aria-current="row.kind === 'event' && row.selectable && row.item.seq === selectedSeq ? 'true' : undefined"
      @focus="row.kind === 'event' && row.selectable ? (focusIndex = index) : undefined"
      @keydown="row.kind === 'event' && row.selectable ? onListKeydown($event, index) : undefined"
    >
      <div class="stack">
        <ToolCard
          v-if="row.kind === 'tool'"
          :name="row.name"
          :args="row.args"
          :status="row.status"
          :result="row.result"
        />

        <ThinkingRow
          v-else-if="row.kind === 'thinking'"
          :body="row.body"
          :running="row.running"
          :since="row.since"
        />

        <RecallCard v-else-if="row.kind === 'recall'" :body="row.body" />

        <!-- A finished turn's process, folded to one line. The answer is the row under it. -->
        <button
          v-else-if="row.kind === 'fold'"
          type="button"
          class="fold-toggle"
          :class="{ 'is-open': row.open }"
          :aria-expanded="row.open ? 'true' : 'false'"
          data-test="session-fold"
          @click="toggleFold(row.key)"
        >
          <Icon name="chevron-down" :size="14" class="fold-chevron" />
          <span class="fold-title">{{ row.open ? t('收起过程') : t('过程') }}</span>
          <span class="fold-label">{{ row.label }}</span>
        </button>

        <template v-else>
          <!-- A long note (the memory the assistant was handed, a summary) folds to its first line: it is context
               for the turn, not part of the conversation, and a screenful of it between two messages is the
               opposite of low density. A short one is just a pill. -->
          <details v-if="layout[index]?.side === 'center' && isLongNote(row.item.body)" class="bubble note-fold" :data-role="row.item.kind">
            <summary>{{ noteTitle(row.item.body) }}</summary>
            <MarkdownBody :body="row.item.body" />
          </details>
          <div v-else class="bubble" :data-role="row.item.kind">
            <MarkdownBody :body="row.item.body" />
          </div>

          <!--
            Who, when, and what can be done — shown on hover or focus and otherwise not at all. The role word is
            there for a screen reader (position is the only thing saying it on screen); the source is an icon,
            because the row beside a microphone does not need the word 「语音」 spelled out.
          -->
          <div class="meta">
            <span class="role sr-only">{{ roleWord(row) }}</span>
            <span v-if="row.item.source && sourceHasChip(row.item.source)" class="source" :title="sourceLabel(row.item.source)">
              <Icon v-if="row.item.source === 'Voice'" name="mic" :size="12" />
              <Icon v-else-if="row.item.source === 'Text'" name="keyboard" :size="12" />
              <Icon v-else-if="row.item.source === 'Schedule'" name="clock" :size="12" />
              <template v-else>{{ sourceLabel(row.item.source) }}</template>
              <span class="sr-only">{{ sourceLabel(row.item.source) }}</span>
            </span>
            <time class="at" :datetime="row.item.at">{{ localTime(row.item.at) }}</time>

            <span v-if="row.item.streaming !== true" class="row-actions" data-test="session-row-actions">
              <button class="ghost row-action" data-test="session-row-copy" :title="t('复制')" @click.stop="copy(row)">
                <Icon name="copy" :size="14" /><span class="sr-only">{{ t('复制') }}</span>
              </button>
              <button
                v-if="restorable(row.item)"
                class="ghost row-action"
                data-test="session-row-restore"
                :title="t('把这条放回输入框')"
                @click.stop="emit('restore', row.item.seq)"
              >
                <Icon name="pencil" :size="14" /><span class="sr-only">{{ t('复用') }}</span>
              </button>
              <button
                v-if="deletable(row.item)"
                class="ghost row-action"
                :class="{ 'is-danger': armed?.seq === row.item.seq }"
                data-test="session-row-delete-inline"
                :title="t('删除最新一次对话，不能恢复')"
                @click.stop="act(row)"
              >
                <Icon v-if="armed?.seq !== row.item.seq" name="trash" :size="14" /><span :class="{ 'sr-only': armed?.seq !== row.item.seq }">{{ armed?.seq === row.item.seq ? t('确认删除') : t('删除') }}</span>
              </button>
              <!-- Armed: the way out sits next to the button that armed it. Without it, the only way back from a
                   mis-press would be Escape. -->
              <button
                v-if="armed?.seq === row.item.seq"
                class="ghost row-action is-quiet"
                data-test="session-row-cancel"
                :title="t('取消删除')"
                @click.stop="cancelArm"
              >
                {{ t('取消') }}
              </button>
              <button
                class="ghost row-action"
                data-test="session-row-withdraw-inline"
                :title="t('撤回到这里：隐藏这条和之后的对话，发送新消息前可以取消')"
                @click.stop="withdraw(row)"
              >
                <Icon name="undo" :size="14" /><span class="sr-only">{{ t('撤回') }}</span>
              </button>
            </span>
          </div>
        </template>
      </div>
    </li>
  </ul>
</template>

<style scoped>
.event-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 0;
}

/* One row = one grid: the stack. `data-first` is what separates
   speakers — a run of the same side sits 4px apart, a change of speaker 20px apart. */
.event-list > li {
  position: relative;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  margin-block-start: var(--space-1);
  outline: none;
}

.event-list > li[data-first='true'] {
  margin-block-start: var(--space-5);
}

.event-list > li:first-child {
  margin-block-start: 0;
}

.stack {
  display: flex;
  flex-direction: column;
  min-inline-size: 0;
}

li[data-side='left'] .stack {
  align-items: stretch;
}

li[data-side='right'] .stack {
  align-items: flex-end;
}

li[data-side='center'] .stack {
  align-items: center;
}

.fold-toggle {
  align-self: flex-start;
  display: inline-flex;
  align-items: center;
  gap: var(--space-2);
  max-inline-size: 100%;
  min-block-size: 1.75rem;
  padding: 0 var(--space-3) 0 var(--space-2);
  border: 1px solid var(--glass-edge);
  border-radius: var(--radius-pill);
  background: var(--surface-2);
  color: var(--text-3);
  font-size: var(--fs-meta);
  white-space: nowrap;
  cursor: pointer;
}

.fold-toggle:hover {
  color: var(--text-2);
}

.fold-title {
  flex: none;
  color: var(--text-2);
}

.fold-label {
  min-inline-size: 0;
  overflow: hidden;
  text-overflow: ellipsis;
}

.fold-chevron {
  flex: none;
  transform: rotate(-90deg);
  transition: transform var(--motion-fast) var(--ease);
}

.fold-toggle.is-open .fold-chevron {
  transform: none;
}

/* What a reader opened sits under its header with a rule beside it, so it reads as part of that fold rather
   than as more of the conversation. */
.event-list > li[data-folded='true'] {
  margin-inline-start: var(--space-3);
  padding-inline-start: var(--space-3);
  border-inline-start: 2px solid var(--glass-edge);
}

.event-list > li[data-folded='true'][data-first='true'] {
  margin-block-start: var(--space-1);
}

.bubble {
  position: relative;
  min-inline-size: 0;
  max-inline-size: min(100%, 44rem);
  padding: var(--space-3) var(--space-4);
  border-radius: var(--radius-md);
  overflow-wrap: anywhere;
}

/* The assistant: a quiet glass panel.

   Capped at the reading measure rather than at the column. `--column` is how wide the page is; `--measure` is
   how wide a line of prose can be before the eye loses the start of the next one, and an answer that fills the
   whole column is the single longest thing anybody reads here. The cap is on the prose inside the bubble, so
   the panel still stretches to the column and a short answer is not a narrow box. */
li[data-side='left'] .bubble {
  max-inline-size: 100%;
  background: var(--glass-1);
  border: 1px solid var(--glass-edge);
  box-shadow: var(--shadow-1);
}

li[data-side='left'] .bubble :deep(.markdown) {
  max-inline-size: var(--measure);
}

/* The reader: a tint of the accent over an opaque glass, so it reads as "yours" without shouting. */
li[data-side='right'] .bubble {
  max-inline-size: min(100%, 36rem);
  background: var(--accent-soft);
  border: 1px solid var(--selected);
  border-end-end-radius: 6px;
}

/* Notes: nobody is speaking, so no bubble — a small pill of text in the middle of the page. */
li[data-side='center'] .bubble {
  max-inline-size: min(100%, 36rem);
  padding: var(--space-1) var(--space-4);
  border-radius: var(--radius-md);
  background: var(--surface-2);
  color: var(--text-2);
  font-size: var(--fs-meta);
  text-align: center;
}

li[data-side='center'] .note-fold {
  inline-size: min(100%, 36rem);
  text-align: start;
}

li[data-side='center'] .note-fold summary {
  cursor: pointer;
  text-align: center;
  list-style: none;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

li[data-side='center'] .note-fold summary::-webkit-details-marker {
  display: none;
}

li[data-side='center'] .note-fold[open] summary {
  margin-block-end: var(--space-2);
}

li[data-side='center'] .bubble :deep(.markdown) {
  font-size: var(--fs-meta);
  line-height: 1.6;
  color: var(--text-2);
}

/* The body is the largest text in the app, and the only thing here anybody reads for longer than a glance. */
.bubble :deep(.markdown) {
  font-size: var(--fs-prose);
  line-height: var(--lh-prose);
  color: var(--text);
}

li:focus-visible .bubble {
  outline: 2px solid var(--accent);
  outline-offset: 2px;
}

/* Present in the layout (so hovering never moves anything) and invisible until it is wanted. */
.meta {
  display: flex;
  align-items: center;
  gap: var(--space-2);
  min-block-size: 1.75rem;
  padding-inline: var(--space-1);
  font-size: var(--fs-meta);
  line-height: var(--lh-meta);
  color: var(--text-3);
  opacity: 0;
  transition: opacity var(--motion-fast) var(--ease);
}

li:hover > .stack > .meta,
li:focus-within > .stack > .meta,
li.is-armed > .stack > .meta {
  opacity: 1;
}

/* A touch screen has no hover; the line is simply there. */
@media (hover: none) {
  .meta {
    opacity: 1;
  }
}

li[data-side='center'] .meta {
  display: none;
}

.meta > * {
  min-inline-size: 0;
}

.source {
  display: inline-flex;
  align-items: center;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.at {
  font-variant-numeric: tabular-nums;
}

.row-actions {
  display: flex;
  align-items: center;
  gap: 2px;
  margin-inline-start: var(--space-1);
}

.row-action {
  min-block-size: 1.75rem;
  padding: 0 var(--space-2);
  border-radius: var(--radius-pill);
  font-size: var(--fs-meta);
  white-space: nowrap;
}

.row-action.is-danger {
  background: var(--error-bg);
  color: var(--error);
}

.row-action.is-quiet {
  color: var(--text-3);
}

/* The caret is the whole point of the streaming row: the text is still arriving. It is the one animation in the
   app that carries meaning rather than decoration, so under reduced motion it stops blinking but stays. */
.streaming .bubble::after {
  content: '▌';
  margin-inline-start: 0.2em;
  color: var(--accent);
  animation: caret 1s steps(2, start) infinite;
}

@keyframes caret {
  50% {
    opacity: 0;
  }
}

@media (prefers-reduced-motion: reduce) {
  .streaming .bubble::after {
    animation: none;
  }
}
</style>
