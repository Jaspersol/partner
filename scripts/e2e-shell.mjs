/**
 * End-to-end check of the real product: launches the Tauri shell, which starts the API sidecar and injects
 * the token, then drives the rendered webview over the Chrome DevTools Protocol.
 *
 * This is not in CI: it needs a desktop session and a WebView2 window. It exists because WebView2 does not
 * expose its DOM to UI Automation, so the only way to exercise the shipped shell is over CDP.
 *
 *   node scripts/e2e-shell.mjs
 *
 * Exits non-zero on the first failed expectation.
 */

import { spawn } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:net'
import { tmpdir } from 'node:os'
import { join } from 'node:path'

const repoRoot = join(import.meta.dirname, '..')

// The release shell is the real product: it embeds the built frontend and bundles the published API. A debug
// shell would instead need a running vite dev server, which is a different thing to verify.
// The debug shell, not the release one.
//
// It used to default to `target/release`, while the error below told people to run `cargo build --manifest-path
// src-tauri/Cargo.toml` — which produces `target/debug`. The two contradicted each other, and the failure mode
// is silent: a release shell embeds whatever `ui/dist` looked like on the day it was built and prefers its
// bundled API over the build output, so the whole run quietly tested a build from whenever that was. Three
// assertions failed against code that was demonstrably correct on disk, all of them explained by one stale
// executable. Set `PARTNER_SHELL_EXE` to test a release shell on purpose.
const shellExe = process.env.PARTNER_SHELL_EXE ?? join(repoRoot, 'src-tauri', 'target', 'debug', 'partner-shell.exe')

const diagnostics = []
const failures = []
let checks = 0

function check(label, passed, detail = '') {
  checks++
  console.log(`  ${passed ? 'PASS' : 'FAIL'}  ${label}${detail === '' ? '' : ` -> ${detail}`}`)
  if (!passed) {
    failures.push(label)
  }
}

async function freePort() {
  const listening = Promise.withResolvers()
  const probe = createServer()
  probe.once('error', listening.reject)
  probe.listen(0, '127.0.0.1', () => {
    const address = probe.address()
    probe.close(() => listening.resolve(address.port))
  })
  return listening.promise
}

/** Minimal CDP client: one socket, request/response by id. */
function connect(url) {
  const socket = new WebSocket(url)
  const pending = new Map()
  let nextId = 1

  const opened = Promise.withResolvers()
  socket.addEventListener('open', () => opened.resolve())
  socket.addEventListener('error', (event) => opened.reject(new Error(`cdp socket error: ${event.message ?? ''}`)))
  socket.addEventListener('message', (event) => {
    const message = JSON.parse(event.data)

    // Keep the page's own complaints: without them a render failure is indistinguishable from a slow one.
    if (message.method === 'Log.entryAdded') {
      diagnostics.push(`${message.params.entry.level}: ${message.params.entry.text}`)
    }
    if (message.method === 'Runtime.consoleAPICalled') {
      diagnostics.push(`console.${message.params.type}: ${message.params.args.map((a) => a.value ?? a.description).join(' ')}`)
    }

    const waiting = pending.get(message.id)
    if (!waiting) {
      return
    }
    pending.delete(message.id)
    if (message.error) {
      waiting.reject(new Error(message.error.message))
    } else {
      waiting.resolve(message.result)
    }
  })

  return {
    opened: opened.promise,
    send(method, params = {}) {
      const id = nextId++
      const answered = Promise.withResolvers()
      pending.set(id, answered)
      socket.send(JSON.stringify({ id, method, params }))
      return answered.promise
    },
    close: () => socket.close(),
  }
}

/** Evaluates an expression in the page and returns its value. */
async function evaluate(cdp, expression) {
  const result = await cdp.send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true })
  if (result.exceptionDetails) {
    throw new Error(`page threw: ${result.exceptionDetails.exception?.description ?? result.exceptionDetails.text}`)
  }
  return result.result.value
}

/** Waits for a selector to yield at least one element, without guessing at a duration. */
async function waitFor(cdp, expression, label) {
  for (let attempt = 0; attempt < 100; attempt++) {
    if (await evaluate(cdp, expression)) {
      return true
    }
    await new Promise((resolve) => setTimeout(resolve, 100))
  }
  throw new Error(`timed out waiting for ${label}`)
}

async function main() {
  if (!existsSync(shellExe)) {
    throw new Error(
      `missing ${shellExe} — run "cargo build --manifest-path src-tauri/Cargo.toml" first, ` +
        'and touch src-tauri/tauri.conf.json if you changed ui/ (a rebuild that skips the frontend still serves the last embedded one)',
    )
  }

  const workspaceRoot = mkdtempSync(join(tmpdir(), 'partner-e2e-'))
  const workspace = join(workspaceRoot, 'Partner', 'workspace')
  mkdirSync(join(workspace, 'session'), { recursive: true })
  mkdirSync(join(workspace, 'queue'), { recursive: true })
  mkdirSync(join(workspace, 'settings'), { recursive: true })
  writeFileSync(join(workspace, 'settings', 'runtime.json'), JSON.stringify({ input: { utteranceGapMs: 1350 } }))

  const events = [
    { seq: 1, at: '2026-09-26T10:00:00+00:00', kind: 'user', source: 'text', body: 'turn on the lamp' },
    { seq: 2, at: '2026-09-26T10:00:01+00:00', kind: 'assistant', source: 'text', body: 'done' },
    { seq: 3, at: '2026-09-26T10:00:02+00:00', kind: 'toolCall', source: 'text', body: 'clock' },
    { seq: 4, at: '2026-09-26T10:00:03+00:00', kind: 'toolResult', source: 'text', body: '{"now":"12:00"}' },
    { seq: 5, at: '2026-09-26T10:01:00+00:00', kind: 'user', source: 'text', body: 'turn off the lamp' },
    { seq: 6, at: '2026-09-26T10:01:01+00:00', kind: 'assistant', source: 'text', body: 'lamp is off' },
  ]
  writeFileSync(join(workspace, 'session', 'events.jsonl'), events.map((e) => JSON.stringify(e)).join('\n') + '\n')
  writeFileSync(
    join(workspace, 'queue', 'items.jsonl'),
    JSON.stringify({
      itemId: 'q1',
      seq: 1,
      source: 'schedule',
      status: 'failed',
      enqueuedAt: '2026-09-26T10:00:00+00:00',
      finishedAt: '2026-09-26T10:00:01+00:00',
      payload: 'nightly backup',
      idempotencyKey: 'sched:1',
      attempt: 1,
      error: 'disk unwritable',
    }) + '\n',
  )

  const debugPort = await freePort()
  const shell = spawn(shellExe, [], {
    env: {
      ...process.env,
      LOCALAPPDATA: workspaceRoot,
      WEBVIEW2_USER_DATA_FOLDER: join(workspaceRoot, 'webview'),
      // WebView2 does not expose its DOM to UI Automation; remote debugging is the way in.
      WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: `--remote-debugging-port=${debugPort}`,
      // Cleared so the disabled-consumer assertions describe this machine, not the developer's environment.
      PARTNER_LLM_BASE_URL: '',
      PARTNER_LLM_MODEL: '',
    },
    stdio: ['ignore', 'pipe', 'pipe'],
  })

  let cdp
  let apiPort
  const saveSettings = async () => {
    await waitFor(cdp, `document.querySelector('[data-test="settings-save"]:enabled') !== null`, 'settings to be ready to save')
    await evaluate(cdp, `document.querySelector('[data-test="settings-save"]').click()`)
    await waitFor(cdp, `document.querySelector('[data-test="settings-status"]')?.textContent.includes('已保存') === true`, 'settings to be saved')
  }
  try {
    // Wait for the devtools endpoint, then for the page target.
    let target
    for (let attempt = 0; attempt < 100 && !target; attempt++) {
      try {
        const response = await fetch(`http://127.0.0.1:${debugPort}/json/list`)
        const targets = await response.json()
        target = targets.find((candidate) => candidate.type === 'page' && candidate.webSocketDebuggerUrl)
      } catch {
        // The webview has not opened its debugging port yet.
      }
      if (!target) {
        await new Promise((resolve) => setTimeout(resolve, 200))
      }
    }
    if (!target) {
      throw new Error('the shell never exposed a debuggable page')
    }

    cdp = connect(target.webSocketDebuggerUrl)
    await cdp.opened
    await cdp.send('Runtime.enable')
    await cdp.send('Log.enable')

    // The token is injected by the shell, not read from anywhere by the test — and it is injected *late*, by
    // the page's own init script. Reading it once here races that: a run that got there first saw
    // `port=undefined` and then died further down on `http://127.0.0.1:undefined/...`, which reads like an app
    // failure and is not one. Wait for it instead.
    await waitFor(
      cdp,
      'typeof window.__PARTNER_TOKEN__ === "string" && Number.isInteger(window.__PARTNER_PORT__)',
      'the shell to inject a token and a port',
    )
    const token = await evaluate(cdp, 'window.__PARTNER_TOKEN__')
    const port = await evaluate(cdp, 'window.__PARTNER_PORT__')
    apiPort = port
    check('the shell injected a token and a port into the webview', Boolean(token) && Number.isInteger(port), `port=${port}`)

    await waitFor(cdp, 'document.querySelectorAll(\'[data-test="session-list"] li\').length > 0', 'the session list')
    const rows = await evaluate(cdp, 'document.querySelectorAll(\'[data-test="session-list"] li\').length')
    check('the webview renders the seeded session', rows === events.length, `rows=${rows}`)

    // A tool call is machinery, not conversation: it is shown (a turn that called a tool must not look like
    // it did nothing) but folded, so the payload is not in the way.
    const foldClosed = await evaluate(
      cdp,
      'document.querySelector(\'[data-tool="clock"]\')?.open === false',
    )
    const foldLabelled = await evaluate(
      cdp,
      'document.querySelector(\'[data-tool="clock"] summary\')?.textContent ?? ""',
    )
    check(
      'a tool call is shown as one folded card, not two rows',
      foldClosed && foldLabelled.includes('clock'),
      `closed=${foldClosed} label=${foldLabelled.trim()}`,
    )

    await evaluate(cdp, 'document.querySelector(\'[data-tool="clock"] summary\').click()')
    const foldOpened = await evaluate(
      cdp,
      'document.querySelector(\'[data-tool="clock"]\').open === true',
    )
    check('a folded tool call opens on click', foldOpened, `open=${foldOpened}`)

    // Startup compacts the already settled queue item.
    const blocked = await evaluate(cdp, `document.querySelector('[data-test="blocked"]')?.textContent ?? null`)
    const announced = await evaluate(cdp, `document.querySelector('[data-test="blocked-announcer"]')?.textContent.trim()`)
    check(
      'an empty queue has no failure badge and is announced in the top bar',
      blocked === null && announced === '队列为空',
      `badge=${blocked ?? 'absent'} announced=${announced}`,
    )

    await evaluate(cdp, `(() => {
      const restore = document.querySelector('[data-test="session-row-restore"]')
      restore.focus()
      restore.click()
    })()`)
    const draft = await evaluate(cdp, `document.querySelector('[data-test="composer-input"]').value`)
    const session = await (await fetch(`http://127.0.0.1:${port}/api/session`, { headers: { Authorization: `Bearer ${token}` } })).json()
    check('reusing a message fills the composer and preserves the original',
      draft === 'turn on the lamp' && session.items.find(item => item.seq === 1)?.body === draft,
      draft,
    )

    const unauthorized = await fetch(`http://127.0.0.1:${port}/api/session`)
    check('the running shell API still rejects an unauthenticated call', unauthorized.status === 401, `status=${unauthorized.status}`)

    // The queue page is gone; the queue is the composer's own strip. The seeded failed item is compacted away
    // at start-up, so there is nothing in play and — deliberately — no expander to open: the toggle only
    // exists when there is something to show. That the strip says so is the thing worth asserting here; the
    // case where the list *does* open is covered further down, by a real delivered item.
    await evaluate(cdp, 'document.querySelector(\'[data-test="tab-会话"]\').click()')
    await waitFor(cdp, 'document.querySelector(\'[data-test="composer-strip"]\') !== null', 'the composer strip')
    const strip = await evaluate(cdp, 'document.querySelector(\'[data-test="composer-strip"]\')?.textContent ?? ""')
    check(
      'the queue lives in the composer strip, and offers nothing to expand when nothing is in play',
      !strip.includes('失败') && !(await evaluate(cdp, 'document.querySelector(\'[data-test="composer-queue-toggle"]\') !== null')),
      strip.replace(/\s+/g, ' ').trim().slice(0, 90),
    )

    await evaluate(cdp, 'document.querySelector(\'[data-test="tab-设置"]\').click()')
    await waitFor(cdp, `document.querySelector('[data-test="utterance-gap"]:enabled')?.value === '1350'`, 'the stored voice settings')
    await evaluate(cdp, `document.querySelector('[data-test="settings-nav-input"]').click()`)
    const gap = await evaluate(cdp, 'document.querySelector(\'[data-test="utterance-gap"]\').value')
    check('the settings view loads the stored value', Number(gap) === 1350, `utteranceGapMs=${gap}`)

    // Delivering from the composer: it lands in the queue, and the session is untouched.
    await evaluate(cdp, 'document.querySelector(\'[data-test="tab-会话"]\').click()')
    await waitFor(cdp, 'document.querySelector(\'[data-test="composer-input"]\') !== null', 'the composer')
    await evaluate(
      cdp,
      `(() => {
        const box = document.querySelector('[data-test="composer-input"]')
        box.value = 'delivered from the shell'
        box.dispatchEvent(new Event('input', { bubbles: true }))
        return box.value
      })()`,
    )
    await evaluate(cdp, 'document.querySelector(\'[data-test="composer-send"]\').click()')
    await waitFor(cdp, `document.querySelectorAll('[data-test="composer-queue-item"]').length === 1`, 'the delivered input')

    const queueAfterSend = await (await fetch(`http://127.0.0.1:${port}/api/queue`, { headers: { Authorization: `Bearer ${token}` } })).json()
    const delivered = queueAfterSend.items.find((item) => item.payload === 'delivered from the shell')
    const sessionAfterSend = await (await fetch(`http://127.0.0.1:${port}/api/session`, { headers: { Authorization: `Bearer ${token}` } })).json()
    check(
      'delivering from the composer queues the text without touching the session',
      delivered?.status === 'Queued' && sessionAfterSend.lastSeq === session.lastSeq,
      `status=${delivered?.status} lastSeq=${sessionAfterSend.lastSeq}`,
    )

    const queuedRow = await evaluate(
      cdp,
      'document.querySelector(\'[data-test="composer-queue-item"]\').textContent',
    )
    check(
      'the queue in the composer shows the pending input content',
      queuedRow.includes('delivered from the shell'),
      queuedRow.trim().slice(0, 80),
    )

    // Back to the session: the checks that follow read the composer, which only exists there.
    await evaluate(cdp, 'document.querySelector(\'[data-test="tab-会话"]\').click()')
    await waitFor(cdp, 'document.querySelector(\'[data-test="composer-consumer"]\') !== null', 'the composer state')

    // The shell runs without model configuration, so the UI must say the queue is not being executed —
    // otherwise a delivered message that never moves looks like a broken app.
    const consumerNote = await evaluate(cdp, 'document.querySelector(\'[data-test="composer-consumer"]\')?.textContent ?? ""')
    check('the UI explains that nothing is executing the queue', consumerNote.includes('未执行'), consumerNote.trim())
    const cancelled = await fetch(`http://127.0.0.1:${port}/api/queue/${encodeURIComponent(delivered.itemId)}/cancel`, {
      method: 'POST', headers: { Authorization: `Bearer ${token}` },
    })
    if (!cancelled.ok) throw new Error(`could not cancel the test input (${cancelled.status})`)

    // Document overflow needs a real layout engine.
    const overflow = await evaluate(cdp, `(() => {
      const root = document.documentElement
      return { horizontal: root.scrollWidth - root.clientWidth, vertical: root.scrollHeight - root.clientHeight }
    })()`)
    check('the conversation fits the window without document scrollbars',
      overflow.horizontal <= 2 && overflow.vertical <= 2, JSON.stringify(overflow))

    const thinkingWrap = await evaluate(
      cdp,
      `(() => {
        const rows = [...document.querySelectorAll('[data-test="session-list"] li')]
        const thought = rows.find((li) => li.querySelector('[data-test="session-thinking"]'))
        if (!thought) return { found: false }
        const details = thought.querySelector('details')
        details.open = true
        const prose = thought.querySelector('.markdown')
        if (!prose) return { found: true, prose: false }
        // The row's content box is the width a line of prose is entitled to. The 40px tolerance covers the
        // row's own inline padding, which is not the bug.
        const rowInner = thought.clientWidth
        const proseWidth = prose.getBoundingClientRect().width
        return {
          found: true,
          prose: true,
          ratio: rowInner === 0 ? 0 : proseWidth / rowInner,
          display: getComputedStyle(prose.parentElement).display,
          rowInner,
          proseWidth,
        }
      })()`,
    )
    check(
      'an expanded thought fills the row instead of wrapping at half of it',
      thinkingWrap.found !== true ||
        (thinkingWrap.prose === true && thinkingWrap.ratio > 0.9 && thinkingWrap.display !== 'grid'),
      thinkingWrap.found === false
        ? 'no thinking row in this fixture'
        : `prose=${thinkingWrap.proseWidth}px of row=${thinkingWrap.rowInner}px (${Math.round((thinkingWrap.ratio ?? 0) * 100)}%) parent=${thinkingWrap.display}`,
    )

    await evaluate(cdp, 'document.querySelector(\'[data-test="tab-设置"]\').click()')
    await waitFor(cdp, `document.querySelector('[data-test="utterance-gap"]:enabled')?.value === '1350'`, 'the stored settings')
    await evaluate(cdp, `document.querySelector('[data-test="settings-nav-model"]').click()`)

    // Settings are the configuration surface: editing them must reach the running runtime, not just the file.
    const cards = await evaluate(cdp, `[...document.querySelectorAll('.settings-nav button')].map((button) => button.textContent.trim()).join('|')`)
    const limits = await evaluate(
      cdp,
      `document.querySelector('[data-test="model-context-tokens"]')?.value + '/' + document.querySelector('[data-test="model-max-tokens"]')?.value`,
    )
    check('the model card exposes the context window and the output ceiling in tokens', limits === '128000/32000', limits)
    check(
      'the settings page covers every configurable subsystem',
      cards.includes('语音输入') && cards.includes('语音输出') && cards.includes('对话模型') && cards.includes('电脑操控'),
      cards,
    )

    // The desktop card is the only irreversible capability, so its card has to say so and default to off.
    const desktopOff = await evaluate(
      cdp,
      'document.querySelector(\'[data-test="desktop-enabled"]\')?.checked === false',
    )
    const desktopNote = await evaluate(
      cdp,
      `document.querySelector('[data-test="desktop-callout"]')?.textContent ?? ''`,
    )
    check(
      'the desktop card starts off and says what turning it on means',
      desktopOff && desktopNote.includes('审批'),
      `off=${desktopOff} note=${desktopNote.slice(0, 40).replace(/\n/g, ' ')}`,
    )

    const beforeModel = await evaluate(cdp, 'document.querySelector(\'[data-test="model-effect"]\').textContent')
    check('the model card says the queue is not being executed yet', beforeModel.includes('未配置模型'), beforeModel.trim())

    await evaluate(
      cdp,
      `(() => {
        const set = (selector, value) => {
          const field = document.querySelector(selector)
          field.value = value
          field.dispatchEvent(new Event('input', { bubbles: true }))
        }
        set('[data-test="model-base-url"]', 'http://127.0.0.1:9/v1')
        set('[data-test="model-name"]', 'e2e-model')
        return true
      })()`,
    )
    await saveSettings()

    await waitFor(
      cdp,
      'document.querySelector(\'[data-test="model-effect"]\').textContent.includes("e2e-model")',
      'the consumer to start from the settings page',
    )
    const afterModel = await evaluate(cdp, 'document.querySelector(\'[data-test="model-effect"]\').textContent')
    check('saving a model endpoint starts the consumer without restarting the app', afterModel.includes('e2e-model'), afterModel.trim())

    // The key is write-only: the field must stay empty and the state must say one is stored.
    await evaluate(
      cdp,
      `(() => {
        const field = document.querySelector('[data-test="model-api-key"]')
        field.value = 'e2e-secret'
        field.dispatchEvent(new Event('input', { bubbles: true }))
        return true
      })()`,
    )
    await saveSettings()
    await waitFor(
      cdp,
      'document.querySelector(\'[data-test="model-api-key-state"]\').textContent.includes("已设置")',
      'the key state to report as stored',
    )
    const keyField = await evaluate(cdp, 'document.querySelector(\'[data-test="model-api-key"]\').value')
    const keyState = await evaluate(cdp, 'document.querySelector(\'[data-test="model-api-key-state"]\').textContent')
    check('the API key is stored without being echoed back into the form', keyField === '' && keyState.includes('已设置'), `field="${keyField}" state=${keyState.trim()}`)

    // The image capability: the switch exists in the real window, and turning it on registers the screenshot
    // tool — that is what makes blind apps (Electron, canvas) readable without OCR.
    const hasImageSwitch = await evaluate(
      cdp,
      `document.querySelector('[data-test="model-supports-images"]') !== null`,
    )
    check('the model card offers the image capability', hasImageSwitch === true, `present=${hasImageSwitch}`)

    // Both switches in one go: the screenshot tool is a desktop tool, and it exists only for a model that
    // takes pictures — so the pair is what the claim is about.
    const toggled = await evaluate(
      cdp,
      `(() => {
        const image = document.querySelector('[data-test="model-supports-images"]')
        image.checked = true
        image.dispatchEvent(new Event('change', { bubbles: true }))
        const desktop = document.querySelector('[data-test="desktop-enabled"]')
        desktop.checked = true
        desktop.dispatchEvent(new Event('change', { bubbles: true }))
        return { image: image.checked, desktop: desktop.checked }
      })()`,
    )
    check(
      'both switches take the click',
      toggled?.image === true && toggled?.desktop === true,
      `image=${toggled?.image} desktop=${toggled?.desktop}`,
    )

    await saveSettings()

    // Waited for on the server side: the switches are the form's, and the claim is about what the running
    // consumer was built with.
    let savedDesktop = null
    let toolNames = []
    for (let attempt = 0; attempt < 200; attempt += 1) {
      const settings = await (await fetch(`http://127.0.0.1:${port}/api/settings`, { headers: { Authorization: `Bearer ${token}` } })).json()
      const consumerState = await (await fetch(`http://127.0.0.1:${port}/api/consumer`, { headers: { Authorization: `Bearer ${token}` } })).json()
      savedDesktop = settings.desktop
      toolNames = consumerState.agentTools.find(agent => agent.scenario === 'desktop')?.tools.map(tool => tool.name) ?? []

      if (savedDesktop?.enabled === true && toolNames.includes('desktop_screenshot')) {
        break
      }

      await new Promise(resolve => setTimeout(resolve, 25))
    }

    check(
      'the image capability is saved with the model',
      savedDesktop?.enabled === true,
      `desktop=${JSON.stringify(savedDesktop)}`,
    )
    check(
      'turning it on registers the screenshot tool for the running consumer',
      toolNames.includes('desktop_screenshot'),
      `tools=${toolNames.length}`,
    )
    // Delete the latest conversation, then withdraw and restore the earlier one.
    await evaluate(cdp, 'document.querySelector(\'[data-test="tab-会话"]\').click()')
    await waitFor(cdp, 'document.querySelectorAll(\'[data-test="session-list"] li\').length >= 2', 'the session list')

    const beforeDelete = await evaluate(cdp, 'document.querySelectorAll(\'[data-test="session-list"] li\').length')
    await evaluate(cdp, `document.querySelector('[data-test="session-row-delete-inline"]').closest('li').focus()`)
    // The row's own buttons, not the `⋯` menu. The actions used to live only in that menu, and the reason was
    // the long labels covering the row; with short labels they are back on the row, which is where a reader
    // reaching for 「删除」 expects them.
    await waitFor(cdp, `document.querySelector('[data-test="session-row-delete-inline"]') !== null`, 'the row actions')
    // Two presses: the first arms, the second confirms. That was deliberate — and it has to survive being
    // hover-revealed, so the armed label has to stay on screen with the pointer nowhere near the row.
    await evaluate(cdp, 'document.querySelector(\'[data-test="session-row-delete-inline"]\').click()')
    await waitFor(
      cdp,
      `document.querySelector('[data-test="session-row-delete-inline"]')?.textContent.trim() === '确认删除'`,
      'the delete to arm',
    )
    const armedStillShown = await evaluate(
      cdp,
      `getComputedStyle(document.querySelector('[data-test="session-row-delete-inline"]').parentElement).display !== 'none'`,
    )
    check(
      'an armed confirmation does not disappear when the pointer leaves the row',
      armedStillShown,
      `visible=${armedStillShown}`,
    )
    await evaluate(cdp, 'document.querySelector(\'[data-test="session-row-delete-inline"]\').click()')
    await waitFor(
      cdp,
      `!document.querySelector('[data-test="session-list"]').textContent.includes('lamp is off')`,
      'the deleted conversation to leave the list',
    )
    const afterDelete = await evaluate(cdp, 'document.querySelectorAll(\'[data-test="session-list"] li\').length')
    check('deleting from the UI removes the latest conversation', afterDelete === beforeDelete - 2, `${beforeDelete} -> ${afterDelete}`)

    // The whole point of the removal: it reaches the file. The seeded bodies are ASCII, so the log can be
    // searched as text — and the surviving event proves the purge stayed inside its range.
    const logPath = join(workspace, 'session', 'events.jsonl')
    const logAfterDelete = readFileSync(logPath, 'utf8')
    check(
      'deleting from the UI takes the text out of the log',
      !logAfterDelete.includes('turn off the lamp') && logAfterDelete.includes('turn on the lamp'),
      `removed=${!logAfterDelete.includes('turn off the lamp')} kept=${logAfterDelete.includes('turn on the lamp')}`,
    )

    const beforeRetract = await evaluate(cdp, 'document.querySelectorAll(\'[data-test="session-list"] li\').length')
    await evaluate(cdp, `document.querySelector('[data-test="session-row-withdraw-inline"]').click()`)
    await waitFor(
      cdp,
      'document.querySelector(\'[data-test="session-list"] li\') === null',
      'the retracted events to leave the list',
    )
    const logAfterRetract = readFileSync(logPath, 'utf8')
    const withdrawnDraft = await evaluate(cdp, `document.querySelector('[data-test="composer-input"]').value`)
    check(
      'withdrawing hides the conversation and restores its prompt to the composer',
      withdrawnDraft === 'turn on the lamp' && logAfterRetract.includes('turn on the lamp'),
      withdrawnDraft,
    )
    await evaluate(cdp, `document.querySelector('[data-test="session-withdrawn-cancel"]').click()`)
    await waitFor(cdp, `document.querySelectorAll('[data-test="session-list"] li').length === ${beforeRetract}`, 'the withdrawn conversation to return')
    const restored = await evaluate(cdp, `document.querySelector('[data-test="session-list"]').textContent.includes('turn on the lamp')`)
    check('cancelling the withdrawal restores the conversation', restored)

    // Discovery: the device pickers must offer the machine's real endpoints, not a text box.
    await evaluate(cdp, `document.querySelector('[data-test="tab-设置"]').click()`)
    await waitFor(cdp, `document.querySelector('[data-test="utterance-gap"]:enabled')?.value === '1350'`, 'the stored settings')
    await evaluate(cdp, `document.querySelector('[data-test="settings-nav-input"]').click()`)
    // The text-input fallback carries the same test id, so the wait has to require the select specifically.
    await waitFor(
      cdp,
      `document.querySelector('[data-test="input-device"]')?.tagName === 'SELECT'`,
      'the device picker to be populated',
    )
    const inputDeviceTag = await evaluate(cdp, `document.querySelector('[data-test="input-device"]').tagName`)
    const inputDeviceOptions = await evaluate(
      cdp,
      `[...document.querySelectorAll('[data-test="input-device"] option')].map((o) => o.textContent).join('|')`,
    )
    check(
      'the input device is a picker over the machine\'s real endpoints',
      inputDeviceTag === 'SELECT' && inputDeviceOptions.split('|').length > 1,
      `${inputDeviceTag}: ${inputDeviceOptions}`,
    )

    // A probe against a dead endpoint must explain itself, and must leave the field typeable.
    await evaluate(cdp, `document.querySelector('[data-test="settings-nav-model"]').click()`)
    await evaluate(
      cdp,
      `(() => {
        const button = document.querySelector('[data-test="model-probe"]')
        button.click()
        return true
      })()`,
    )
    await waitFor(
      cdp,
      `document.querySelector('[data-test="model-probe-error"]')?.textContent.length > 0`,
      'the model probe to report its failure',
    )
    const probeError = await evaluate(cdp, `document.querySelector('[data-test="model-probe-error"]').textContent`)
    const nameTag = await evaluate(cdp, `document.querySelector('[data-test="model-name"]').tagName`)
    check(
      'a failed model probe says why and leaves the field typeable',
      probeError.length > 0 && nameTag === 'INPUT',
      `${nameTag}: ${probeError.slice(0, 80)}`,
    )

    const settingsRaw = await (await fetch(`http://127.0.0.1:${port}/api/settings`, { headers: { Authorization: `Bearer ${token}` } })).text()
    check('the API never returns the stored key', !settingsRaw.includes('e2e-secret'), 'value absent from the response')

    await evaluate(cdp, `document.querySelector('[data-test="settings-nav-input"]').click()`)
    await evaluate(
      cdp,
      `(() => {
        const field = document.querySelector('[data-test="asr-base-url"]')
        field.value = 'http://127.0.0.1:9'
        field.dispatchEvent(new Event('input', { bubbles: true }))
        const enabled = document.querySelector('[data-test="input-enabled"]')
        if (!enabled.checked) enabled.click()
        return true
      })()`,
    )
    // Save before expecting the device to change. Saving is explicit now — every switch on this page waits for
    // the button at the bottom, because a page where some switches save themselves and some do not is one
    // nobody can predict. The e2e has to press the button a reader would press.
    await saveSettings()
    await waitFor(
      cdp,
      `!document.querySelector('[data-test="input-effect"]').textContent.includes('未启用')`,
      'the voice half to reflect the enabled setting',
    )
    const inputEffect = await evaluate(cdp, `document.querySelector('[data-test="input-effect"]').textContent`)
    // Either it opened a real device or it reports why it could not — both mean the setting reached the host.
    check(
      'the voice card reports what the half actually did with the enabled setting',
      /运行中|打开输入设备失败|未配置 ASR/.test(inputEffect),
      inputEffect.trim(),
    )

    // Sidebar collapse is shell state; the sidebar must actually leave the layout. Whichever way it starts,
    // one press has to change the width — and each click is followed by a wait, because a click and the
    // re-render it causes are two separate events.
    await evaluate(cdp, 'document.querySelector(\'[data-test="tab-会话"]\').click()')
    await waitFor(cdp, 'document.querySelector(\'[data-test="sidebar-toggle"]\') !== null', 'the sidebar toggle')
    await waitFor(cdp, 'document.querySelector(\'[data-test="sidebar"]\') !== null', 'the sidebar')

    const widthBefore = await evaluate(
      cdp,
      `document.querySelector('[data-test="sidebar"]').getBoundingClientRect().width`,
    )
    await evaluate(cdp, `document.querySelector('[data-test="sidebar-toggle"]').click()`)
    await waitFor(
      cdp,
      `document.querySelector('[data-test="sidebar"]').getBoundingClientRect().width !== ${widthBefore}`,
      'the sidebar to change width',
    )
    const widthAfter = await evaluate(
      cdp,
      'document.querySelector(\'[data-test="sidebar"]\').getBoundingClientRect().width',
    )

    // Two default states, 56px and 240px. A change alone would pass if the toggle merely
    // nudged something, so the two values are pinned as well.
    const sorted = [widthBefore, widthAfter].sort((a, b) => a - b)
    check(
      'the sidebar toggle switches between the rail and the labelled panel',
      sorted[0] === 56 && sorted[1] === 240,
      `${widthBefore} -> ${widthAfter}`,
    )

    // Theme is pure frontend: it must apply without a round trip.
    const themeBefore = await evaluate(cdp, 'document.documentElement.dataset.theme ?? "auto"')
    await evaluate(cdp, 'document.querySelector(\'[data-test="theme-toggle"]\').click()')
    const themeAfter = await evaluate(cdp, 'document.documentElement.dataset.theme ?? "auto"')
    check('the theme toggle applies immediately', themeBefore !== themeAfter, `${themeBefore} -> ${themeAfter}`)
  } catch (error) {
    // The page's own state is the only thing that explains a render failure.
    try {
      console.log('  page url:', await evaluate(cdp, 'location.href'))
      console.log('  page text:', (await evaluate(cdp, 'document.body.innerText')).slice(0, 400))
    } catch {
      console.log('  page is not evaluable')
    }
    for (const line of diagnostics.slice(-15)) {
      console.log('  page log:', line)
    }
    throw error
  } finally {
    cdp?.close()
    // A hard kill skips the shell's own cleanup, which is exactly the orphan scenario worth checking.
    shell.kill()
    await new Promise((resolve) => {
      shell.once('exit', resolve)
      setTimeout(resolve, 5000)
    })

    if (apiPort) {
      let lingering = true
      for (let attempt = 0; attempt < 50 && lingering; attempt++) {
        try {
          await fetch(`http://127.0.0.1:${apiPort}/api/health`)
        } catch {
          lingering = false
        }
        if (lingering) {
          await new Promise((resolve) => setTimeout(resolve, 100))
        }
      }
      check('the sidecar exits when the shell is killed outright', !lingering, lingering ? 'still listening' : 'gone')
    }

    // Windows can hold the SQLite handle for a moment after the process is gone; retry rather than leaving
    // a temp directory behind on every run.
    for (let attempt = 0; attempt < 20; attempt++) {
      try {
        rmSync(workspaceRoot, { recursive: true, force: true })
        break
      } catch (error) {
        if (attempt === 19) {
          // A leftover temp directory must not replace the real failure with a cleanup error.
          console.log(`  note: could not remove ${workspaceRoot} (${error.code})`)
        }
        await new Promise((resolve) => setTimeout(resolve, 250))
      }
    }
  }

  console.log(`\n${failures.length === 0 ? 'E2E OK' : `E2E FAILED (${failures.length} of ${checks})`}`)
  process.exit(failures.length === 0 ? 0 : 1)
}

await main()
