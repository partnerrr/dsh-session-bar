// SPDX-License-Identifier: MIT
/**
 * dsh-session-bar — desktop top status bar for live DeepSeek Harness sessions.
 *
 * Collects active agents (excluding subagent sessions), keeping only sessions that
 * are currently running or waiting for interaction:
 *   interactive -> yellow (pending approval/question)
 *   running     -> green
 * Stopped/ended sessions are omitted so the bar hides when nothing is active.
 * Writes a per-host state file for the WinForms overlay and keeps the overlay
 * process alive.
 */
import { spawn } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import Schema from '@deepseek-ai/schemastery'

export const name = 'session-bar'

export const inject = ['agents', 'sessionTitle', 'typertGateway']

export const Config = Schema.object({
  enabled: Schema.boolean().default(true),
  intervalMs: Schema.number().default(500),
  maxTitleChars: Schema.number().default(8),
})

const PLUGIN_DIR = path.dirname(fileURLToPath(import.meta.url))
const BAR_EXE = path.join(PLUGIN_DIR, 'bar', 'DshSessionBar.exe')

const STATE_PRIORITY = { interactive: 0, running: 1 }

function shortTitle(title, maxChars) {
  const clean = String(title || '').replace(/\s+/g, ' ').trim() || '新会话'
  const chars = Array.from(clean)
  const max = Math.max(2, Math.floor(maxChars || 8))
  return chars.length > max ? chars.slice(0, max).join('') + '…' : chars.join('')
}

function isTopLevel(agent) {
  try {
    const header = agent?.session?.header
    if (!header) return true
    if (header.origin === 'subagent') return false
    if (typeof header.delegationDepth === 'number' && header.delegationDepth > 0) return false
    return true
  } catch {
    return true
  }
}

export function apply(ctx, config) {
  const cfg = {
    enabled: true,
    intervalMs: 500,
    maxTitleChars: 8,
    ...(config || {}),
  }
  if (!cfg.enabled) return
  cfg.intervalMs = Math.max(200, Number(cfg.intervalMs) || 500)

  const log = {
    info: (message) => ctx.logger?.info?.(`[session-bar] ${message}`),
    warn: (message) => ctx.logger?.warn?.(`[session-bar] ${message}`),
  }

  const stateDir = path.join(os.homedir(), '.dsh', 'session-bar')
  const stateFile = path.join(stateDir, `state-${process.pid}.json`)
  const pidFile = path.join(stateDir, 'bar.pid')

  try {
    fs.mkdirSync(stateDir, { recursive: true })
  } catch (error) {
    log.warn(`cannot create state dir: ${error?.message || error}`)
    return
  }

  /** id -> { title, short, order } captured while the agent was live. */
  const known = new Map()
  let orderSeq = 0
  let barProc = null
  let lastSpawnAttempt = 0
  let disposed = false
  let scheduled = false
  let timer = null

  const offs = []

  function titleOf(agent) {
    try {
      const snapshot = ctx.sessionTitle.get(agent.session)
      const title = snapshot?.title
      if (typeof title === 'string' && title.trim()) return title.trim()
    } catch {
      /* ignore */
    }
    try {
      const base = path.basename(agent?.session?.header?.cwd || '')
      if (base) return base
    } catch {
      /* ignore */
    }
    return ''
  }

  function pendingInteractive() {
    const ids = new Set()
    try {
      const events = ctx.typertGateway.getPendingRemoteEvents()
      for (const entry of events) {
        if (!entry) continue
        if (entry.event !== 'approval/request' && entry.event !== 'user-questions/request') continue
        ids.add(String(entry.agentId))
      }
    } catch {
      /* ignore */
    }
    return ids
  }

  function buildSessions() {
    const interactive = pendingInteractive()
    const sessions = []

    for (const agent of ctx.agents.list()) {
      try {
        if (!isTopLevel(agent)) continue
        const id = String(agent.id ?? agent.session?.id ?? '')
        if (!id) continue
        const title = titleOf(agent)
        const short = shortTitle(title, cfg.maxTitleChars)
        const prev = known.get(id)
        const order = prev ? prev.order : orderSeq++
        known.set(id, { title: title || short, short, order })
        let state = ''
        if (interactive.has(id)) state = 'interactive'
        else if (agent.status === 'running') state = 'running'
        if (!state) continue
        sessions.push({ id, title: title || short, short, state, order })
      } catch {
        /* skip a bad agent */
      }
    }

    sessions.sort(
      (a, b) =>
        (STATE_PRIORITY[a.state] ?? 9) - (STATE_PRIORITY[b.state] ?? 9) || a.order - b.order,
    )
    return sessions
  }

  function writeState() {
    if (disposed) return
    try {
      const sessions = buildSessions()
      const data = {
        version: 1,
        hostPid: process.pid,
        updatedAt: Date.now(),
        sessions,
      }
      const tmp = `${stateFile}.tmp`
      fs.writeFileSync(tmp, JSON.stringify(data), 'utf8')
      fs.renameSync(tmp, stateFile)
    } catch (error) {
      log.warn(`state write failed: ${error?.message || error}`)
    }
  }

  function barPidFresh() {
    try {
      const stat = fs.statSync(pidFile)
      return Date.now() - stat.mtimeMs < 5000
    } catch {
      return false
    }
  }

  function spawnBar() {
    if (disposed) return
    const now = Date.now()
    if (now - lastSpawnAttempt < 1500) return
    lastSpawnAttempt = now
    if (!fs.existsSync(BAR_EXE)) {
      log.warn(`bar executable missing: ${BAR_EXE}`)
      return
    }
    if (barPidFresh()) return
    if (barProc && barProc.exitCode === null) return
    try {
      const child = spawn(BAR_EXE, [stateDir], {
        windowsHide: true,
        stdio: 'ignore',
        detached: false,
      })
      barProc = child
      child.on('error', (error) => {
        log.warn(`bar spawn failed: ${error?.message || error}`)
        if (barProc === child) barProc = null
      })
      child.on('exit', () => {
        if (barProc === child) barProc = null
      })
    } catch (error) {
      log.warn(`bar spawn threw: ${error?.message || error}`)
      barProc = null
    }
  }

  function tick() {
    if (disposed) return
    writeState()
    spawnBar()
  }

  function schedule() {
    if (scheduled || disposed) return
    scheduled = true
    setImmediate(() => {
      scheduled = false
      tick()
    })
  }

  function onCreated(info) {
    const agent = info?.agent
    if (agent && isTopLevel(agent)) {
      try {
        const id = String(agent.id ?? agent.session?.id ?? '')
        if (id) {
          const title = titleOf(agent)
          known.set(id, {
            title: title || '新会话',
            short: shortTitle(title, cfg.maxTitleChars),
            order: orderSeq++,
          })
        }
      } catch {
        /* ignore */
      }
    }
    schedule()
  }

  function onDisposed(info) {
    const id = String(info?.agent?.id ?? info?.agent?.session?.id ?? '')
    if (id && isTopLevel(info?.agent)) {
      known.delete(id)
    }
    schedule()
  }

  try {
    offs.push(ctx.on('agent/created', onCreated))
    offs.push(ctx.on('agent/status', schedule))
    offs.push(ctx.on('agent/disposed', onDisposed))
  } catch (error) {
    log.warn(`event subscription failed: ${error?.message || error}`)
  }

  timer = setInterval(tick, cfg.intervalMs)
  ctx.effect?.(() => () => {
    disposed = true
    if (timer) clearInterval(timer)
    for (const off of offs) {
      try {
        off?.()
      } catch {
        /* ignore */
      }
    }
    try {
      if (fs.existsSync(stateFile)) fs.unlinkSync(stateFile)
    } catch {
      /* ignore */
    }
    try {
      if (barProc && barProc.exitCode === null) barProc.kill()
    } catch {
      /* ignore */
    }
    barProc = null
  })

  // Initial write so the bar has data before its first paint.
  tick()
  log.info(`running; state dir ${stateDir}`)
}
