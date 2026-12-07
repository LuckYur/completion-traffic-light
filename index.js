/**
 * Host half of the completion traffic light.
 *
 * On the Desktop build it owns a small always-on-top window that sits outside
 * the application window and mirrors the aggregate turn state:
 *
 *   red    — at least one Session is running a turn
 *   amber  — a Session waits for an answer
 *   green  — every turn finished (the light glows for a few seconds on the transition)
 *   idle   — nothing has run in this process yet
 *
 * The window is a native Win32 process; this plugin publishes the state to a
 * file it watches, restarts it when it crashes, and exposes two small HTTP
 * routes that let the window ask the UI to focus a waiting Session.
 */
import { spawn } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

const WINDOW_EXE = fileURLToPath(new URL('./floating-window.exe', import.meta.url))

/** How long one long-poll waits for a click before answering `open: false`. */
const OPEN_TIMEOUT_MS = 25000
/** How often a pending click is looked for while a long-poll is open. */
const OPEN_POLL_MS = 120
/** A click older than this is stale: the page was closed when it happened. */
const OPEN_STALE_MS = 5000

/** Electron's Node mode marks the Desktop host; other profiles render in-page only. */
function isDesktopHost() {
  return process.platform === 'win32' && process.env.ELECTRON_RUN_AS_NODE === '1'
}

/** Directory the window and this plugin share for their small command files. */
function dataDir() {
  const dir = join(process.env.LOCALAPPDATA ?? tmpdir(), 'dsh-completion-traffic-light')
  mkdirSync(dir, { recursive: true })
  return dir
}

/**
 * Start the floating window and keep its state file in step with live turns.
 * @param ctx - the plugin context owning the window lifetime.
 * @param config - optional row config; `window: false` disables the floating window.
 */
export function apply(ctx, config) {
  if (!isDesktopHost()) return
  if (config !== undefined && config !== null && config.window === false) return

  const stateFile = join(mkdtempSync(join(tmpdir(), 'dsh-traffic-light-')), 'state.txt')
  // The line is `state|runningCount|waitingCount`, with `:<epoch-ms>` appended
  // when the state is `done` so the window knows when to start the finish glow.
  let lastLine = ''
  let ready = true
  function publish(state, running, waiting) {
    if (!ready) return
    const key = `${state}|${running}|${waiting}`
    if (key === lastLine) return
    lastLine = key
    try {
      writeFileSync(stateFile, state === 'done' ? `${key}:${Date.now()}` : key)
    } catch (error) {
      console.warn('completion-traffic-light: could not publish state', error)
    }
  }
  writeFileSync(stateFile, 'idle|0|0')

  let child
  let disposed = false
  let restarts = 0
  let restartTimer
  let resetTimer
  function startWindow() {
    ready = true
    try {
      child = spawn(WINDOW_EXE, [
        '-StateFile', stateFile,
        '-ParentPid', String(process.pid),
      ], { windowsHide: true, stdio: 'ignore' })
    } catch (error) {
      console.warn('completion-traffic-light: could not open the floating window', error)
      ready = false
      return
    }
    child.on('error', error => {
      console.warn('completion-traffic-light: floating window failed', error)
      ready = false
    })
    child.on('spawn', () => {
      // A window that stays up for 30 seconds counts as healthy again, so a later
      // crash restarts from the short delay instead of the long one.
      clearTimeout(resetTimer)
      resetTimer = setTimeout(() => { restarts = 0 }, 30000)
    })
    child.on('exit', code => {
      if (disposed) return
      // The "关闭红绿灯" menu exits cleanly; a crash or an outside kill is retried.
      if (code === 0) return
      restarts += 1
      const delay = Math.min(30000, 1000 * 2 ** Math.min(restarts, 5))
      console.warn(`completion-traffic-light: floating window exited (${code}); restarting in ${delay}ms`)
      restartTimer = setTimeout(startWindow, delay)
    })
  }
  startWindow()
  ctx.effect(() => () => {
    disposed = true
    clearTimeout(restartTimer)
    clearTimeout(resetTimer)
    try { child?.kill() } catch { /* the window already exited */ }
  })

  const active = new Set()
  let started = false
  /**
   * Read the Sessions whose clients still wait for an answer (AskUserQuestion or
   * an approval). Only a live Session counts, so a request left over from a
   * closed or idle Session cannot keep the light amber or hijack a click.
   * @returns the ids of the waiting Sessions, oldest entry first.
   */
  function pendingSessions() {
    const gateway = ctx.get('typertGateway')
    if (gateway === undefined || typeof gateway.getPendingRemoteEvents !== 'function') return []
    try {
      const ids = []
      for (const entry of gateway.getPendingRemoteEvents()) {
        if ((entry.event === 'user-questions/request' || entry.event === 'approval/request') &&
            active.has(entry.agentId) && !ids.includes(entry.agentId)) ids.push(entry.agentId)
      }
      return ids
    } catch (error) {
      console.warn('completion-traffic-light: could not read pending requests', error)
      return []
    }
  }
  /** @returns the Session a click should open, or `undefined` when nothing is live. */
  function targetSession() {
    const waiting = pendingSessions()
    if (waiting.length > 0) return waiting[0]
    for (const sessionId of active) return sessionId
    return undefined
  }
  function sync() {
    const waiting = pendingSessions().length
    const state = waiting > 0 ? 'waiting' : active.size > 0 ? 'running' : (started ? 'done' : 'idle')
    publish(state, active.size, waiting)
  }
  const pendingTimer = setInterval(sync, 300)
  ctx.effect(() => () => clearInterval(pendingTimer))

  // ---- clicks from the floating window -------------------------------------

  /** The window drops this marker file when the user clicks it. */
  let openFile
  function openRequestFile() {
    if (openFile === undefined) openFile = join(dataDir(), 'open-request.txt')
    return openFile
  }
  /** @returns true when a click was waiting for someone to pick it up. */
  function consumeOpenRequest() {
    const file = openRequestFile()
    try {
      if (!existsSync(file)) return false
      let stamp = 0
      try {
        stamp = Number(readFileSync(file, 'utf8').trim())
      } catch {
        stamp = 0
      }
      unlinkSync(file)
      // A click only means something while a page is watching for it; a marker
      // left behind by a closed page must not fire a jump when it reopens.
      if (!Number.isFinite(stamp) || Date.now() - stamp > OPEN_STALE_MS) return false
      return true
    } catch {
      return false
    }
  }

  /** Resolvers of the long-polls that wait for a click right now. */
  const waiters = new Set()
  /** Hand a click to the page that asked first; other tabs must not jump too. */
  function flushOpenRequests() {
    if (waiters.size === 0 || !consumeOpenRequest()) return
    const first = waiters.values().next()
    if (first.done) return
    waiters.delete(first.value)
    first.value({ open: true, sessionId: targetSession() })
  }
  const openTimer = setInterval(flushOpenRequests, OPEN_POLL_MS)
  ctx.effect(() => () => {
    clearInterval(openTimer)
    for (const resolve of waiters) resolve({ open: false })
    waiters.clear()
  })

  const webServer = ctx.get('webServer')
  if (webServer !== undefined && typeof webServer.register === 'function') {
    // Long-poll: the page keeps one request open and this Host answers it the
    // moment the window is clicked, so the jump needs no 500 ms polling loop.
    ctx.effect(() => webServer.register({
      kind: 'exact',
      path: '/plugins/completion-traffic-light/open',
      handler: (_req, res) => new Promise(resolve => {
        const answer = payload => {
          try {
            res.writeHead(200, { 'content-type': 'application/json', 'cache-control': 'no-store' })
            res.end(JSON.stringify(payload))
          } catch {
            /* the page navigated away before the answer */
          }
          resolve()
        }
        if (consumeOpenRequest()) {
          answer({ open: true, sessionId: targetSession() })
          return
        }
        const waiter = payload => {
          clearTimeout(timer)
          waiters.delete(waiter)
          answer(payload)
        }
        const timer = setTimeout(() => {
          waiters.delete(waiter)
          answer({ open: false })
        }, OPEN_TIMEOUT_MS)
        waiters.add(waiter)
      }),
    }))
    // The dock light asks this one for its target directly, without waiting.
    ctx.effect(() => webServer.register({
      kind: 'exact',
      path: '/plugins/completion-traffic-light/target',
      handler: (_req, res) => {
        res.writeHead(200, { 'content-type': 'application/json', 'cache-control': 'no-store' })
        res.end(JSON.stringify({ sessionId: targetSession() ?? null }))
      },
    }))
  }

  ctx.on('api-session/status', (sessionId, running) => {
    if (running) {
      active.add(sessionId)
      started = true
    } else {
      active.delete(sessionId)
    }
    sync()
  })

  const agents = ctx.get('agents')
  if (agents !== undefined) {
    for (const agent of agents.list()) {
      if (agent.status !== 'running') continue
      active.add(agent.session.id)
      started = true
    }
    sync()
  }
}
