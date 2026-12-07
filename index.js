/**
 * Host half of the completion traffic light.
 *
 * On the Desktop build it owns a small always-on-top window that sits outside
 * the application window and mirrors the aggregate turn state:
 *
 *   red    — at least one Session is running a turn
 *   green  — every turn finished (the light glows for a few seconds on the transition)
 *   idle   — nothing has run in this process yet
 *
 * The window is a PowerShell WinForms process; this plugin only publishes the
 * state to a file it polls, and kills it when the plugin is disposed or the
 * Host exits.
 */
import { spawn } from 'node:child_process'
import { mkdtempSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

const WINDOW_EXE = fileURLToPath(new URL('./floating-window.exe', import.meta.url))

/** Electron's Node mode marks the Desktop host; other profiles render in-page only. */
function isDesktopHost() {
  return process.platform === 'win32' && process.env.ELECTRON_RUN_AS_NODE === '1'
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
   * Count the Sessions whose clients still wait for an answer (AskUserQuestion
   * or an approval). The turn keeps running meanwhile, so this outranks the
   * running state.
   * @returns how many live Sessions are waiting for the user.
   */
  function countPending() {
    const gateway = ctx.get('typertGateway')
    if (gateway === undefined || typeof gateway.getPendingRemoteEvents !== 'function') return 0
    try {
      // Only a Session whose turn is still live can be waiting for the user; a
      // request left over from a closed or idle Session must not keep the light amber.
      let count = 0
      for (const entry of gateway.getPendingRemoteEvents()) {
        if ((entry.event === 'user-questions/request' || entry.event === 'approval/request') &&
            active.has(entry.agentId)) count += 1
      }
      return count
    } catch (error) {
      console.warn('completion-traffic-light: could not read pending requests', error)
      return 0
    }
  }
  function sync() {
    const waiting = countPending()
    const state = waiting > 0 ? 'waiting' : active.size > 0 ? 'running' : (started ? 'done' : 'idle')
    publish(state, active.size, waiting)
  }
  const pendingTimer = setInterval(sync, 300)
  ctx.effect(() => () => clearInterval(pendingTimer))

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
