/**
 * dsh-session-progress — host half.
 *
 * Real sampler: while a turn is running, every `intervalMs` this asks a cheap
 * model how far the turn has got. The model sees a trimmed transcript of the
 * current turn and answers one line of JSON, `{"p":0-100,"note":"…"}`. The
 * parsed `p` drives the band painted on the session row by the client half.
 *
 * Progress is monotonic inside a turn and never reaches 100 from the model:
 * only the durable `turn/end` event completes it.
 *
 * Every model call is recorded (raw output included) and served at
 * `/plugins/dsh-session-progress/log`, which is what the settings page shows.
 */

import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { spawn } from 'node:child_process'
import { fileURLToPath } from 'node:url'

const EVENTS_PATH = '/plugins/dsh-session-progress/events'
const SNAPSHOT_PATH = '/plugins/dsh-session-progress/snapshot'
const DEBUG_PATH = '/plugins/dsh-session-progress/debug'
const LOG_PATH = '/plugins/dsh-session-progress/log'
const CONFIG_PATH = '/plugins/dsh-session-progress/config'
/**
 * WorkBuddy runs, read through the optional `workbuddy` service. This is a
 * different thing from a DSH turn: WB has `phase`/`state`, not a percentage, so
 * it is served on its own endpoint and drawn in its own column. Nothing here
 * touches the sampler.
 */
const WB_PATH = '/plugins/dsh-session-progress/wb'
/** How many finished WB runs the panel asks for. */
const WB_HISTORY = 12
/** The service scans a log directory; this keeps the panel from re-scanning. */
const WB_CACHE_MS = 2000

/** UI overrides survive restarts here, outside the profile's patch file. */
const STATE_FILE = process.env.DSP_STATE_FILE
  ? path.resolve(process.env.DSP_STATE_FILE)
  : path.join(os.homedir(), '.dsh', 'session-progress.config.json')

/** Paint tick. Cheap: it only re-broadcasts the current frame. */
const TICK_MS = 2000
/** Live samples kept in memory (per running turn). */
const LOG_LIMIT = 300
/** Closed turns kept on disk and shown in the history column. */
const HISTORY_LIMIT = 600

/**
 * Model output worth keeping in memory, but not on disk: the history column
 * only ever shows `note`, while `raw` per sample can reach two thousand
 * characters and the log holds up to nine hundred samples.
 */
const RAW_IN_FILE = 400

/** An idle stream still gets a comment ping, so no hop quietly times it out. */
const IDLE_PING_MS = 30000

/**
 * Sample log persisted next to the config file. Closed turns are what the
 * history column reads; live turns are written too, so a crash turns them
 * into "interrupted" turns instead of losing them.
 */
const LOG_FILE = (() => {
  if (process.env.DSP_LOG_FILE) return path.resolve(process.env.DSP_LOG_FILE)
  // Tests point DSP_STATE_FILE at a throwaway file; derive the log name from
  // it so two runs never share a history (they used to: same temp directory).
  if (process.env.DSP_STATE_FILE) return STATE_FILE.replace(/\.json$/i, '') + '.log.json'
  return path.join(path.dirname(STATE_FILE), 'session-progress.log.json')
})()

/**
 * Liveness beacon for the desktop widget. Process.GetProcessById cannot see
 * processes outside its own sandbox, so the widget must not infer "DSH died"
 * from a failed handle; this file is the authority instead. Touched every 5s
 * while DSH runs, so a reader treats a timestamp older than 30s as "gone".
 */
const BEAT_FILE = path.join(path.dirname(LOG_FILE), 'session-progress.host.json')

const DEFAULT_CONFIG = {
  enabled: true,
  provider: 'deepseek-account',
  model: 'deepseek-flash',
  reasoningEffort: 'off',
  /** Delay before the first sample of a turn (let the model do something first). */
  firstDelayMs: 8000,
  intervalMs: 30000,
  /** Re-sample this soon after the user speaks mid-turn, so the correction lands. */
  interjectDelayMs: 2500,
  maxSessions: 3,
  /** Experimental: the fill marches through a rainbow instead of one colour. */
  rainbow: false,
  maxContextChars: 6000,
  timeoutMs: 30000,
  /** Seed width while the first sample is in flight. */
  seedP: 4,
  /** Look of the band: colour, opacity and one of LOOK_STYLES. */
  color: '#90AFFF',
  opacity: 0.6,
  style: 'band',
  /** The flow: master switch, speed, and how far the effect is allowed to go. */
  flow: true,
  flowSpeed: 'slow',
  flowQuality: 'medium',
  /** Panel skin: 'apple' is the grouped layout, 'classic' the pre-0.21 one. */
  panelStyle: 'apple',
  /** Desktop widget: start it with DSH and let it die with DSH. */
  widget: true,
  /** Explicit widget exe; empty means auto-discover. */
  widgetPath: '',
}

const FLOW_SPEEDS = ['slow', 'normal', 'fast']
const FLOW_QUALITIES = ['refract', 'high', 'medium', 'low', 'off']

/** The band styles the client knows how to draw. */
const LOOK_STYLES = ['band', 'solid', 'underline', 'stripe', 'glow', 'segments']

/** Skins the progress-log panel knows how to draw. */
const PANEL_STYLES = ['apple', 'classic']

const SYSTEM_PROMPT = [
  '你在监听一个编程助手正在执行的这一轮任务，估计它完成了多少。',
  '只输出一行 JSON，不要代码块、不要解释：{"p":<0-100 的整数>,"note":"<不超过 16 字的阶段名>"}',
  '规则：',
  '1. 进度可以上升也可以下降：提示里会给出你上一次给的数字和当时的阶段名。',
  '   自上次之后有新进展就上调；卡住了、在返工、或者上次估高了就下调。',
  '   不要为了"看起来在推进"而硬抬，也不要把上一次的数字当成底线。',
  '2. 不要把 p 报成 100——收尾由宿主判定，你最大报到 95。',
  '3. 刚开工、只有用户提问时 p 应该很低（0-15）。',
  '4. note 写当前阶段，例如「读代码」「改接口」「跑测试」「等用户」。',
  '5. 判断时以「对照要点」里的时间、工具调用次数与报错字样为硬证据：还在调用工具、',
  '   或者刚跑过命令，就不要写「等用户」；只有记录确实停在等回复时才这么写。',
  '6. 进度要贴着证据走：记录里已经在写文件、跑测试、生成产物，或者最近一步只有文字、',
  '   没有再调用工具，说明这一轮已进中后段，不要因为「还没看到结果」就给个位数；',
  '   反过来，还在读代码、查资料时不要虚报到七八十。',
].join('\n')

/**
 * What the painted number becomes for one sample.
 *
 * The model is told which number it gave last time and the stage it named then;
 * it decides the direction itself, so a stuck or over-estimated turn may move
 * backwards. The only rule kept here is the range: 0–95, because the host owns
 * 100 (the durable turn end paints it).
 */
export const nextProgress = (current, parsed) => {
  // `Number(null)` and `Number('')` are both 0, which would read as "the model
  // said zero"; a missing estimate must leave the band where it is instead.
  const keep = () => Math.max(0, Math.min(95, Math.round(Number(current) || 0)))
  if (parsed === null || parsed === undefined || parsed === '') return keep()
  const value = Number(parsed)
  if (!Number.isFinite(value)) return keep()
  return Math.max(0, Math.min(95, Math.round(value)))
}

/**
 * Loop detection. A turn that keeps re-running the same failing step gives the
 * same number every round, so "the number stopped moving" is the cheap signal
 * that something is going in circles — the words are a hint, not the rule.
 */
export const STALL_FLAT = 2
export const STALL_SAMPLES = 4
export const STALL_STUCK = 8
/** How many samples of the running turn we keep to judge the shape of it. */
export const LOOP_WINDOW = 8
/** Zig-zags inside the window that read as "trying the same thing again". */
export const LOOP_WARN = 3
export const LOOP_STUCK = 4
/** Total distance walked inside the window before a zig-zag is worth naming. */
export const LOOP_CHURN = 18
export const LOOP_CHURN_STUCK = 30
export const FAILURE_HINTS = [
  '失败',
  '报错',
  '错误',
  '未通过',
  '不通过',
  'failed',
  'error',
]

/* ---------------------------------------------------------------- WorkBuddy */

/**
 * WorkBuddy is a *different* progress source, and deliberately not folded into
 * a percentage: a WB run only knows `phase` (running/history) and, once done,
 * a `state` (ok/fail/killed/stale). Inventing a number for it would be a lie
 * dressed as a measurement, so the panel shows state instead — see WB_STATE_*.
 */
export const WB_STATE_LABEL = {
  running: '运行中',
  ok: '完成',
  fail: '失败',
  killed: '被终止',
  stale: '已中断',
}

/** `20261103-003656` -> epoch ms, or null when it is not that shape. */
function wbStamp(value) {
  const text = String(value || '')
  const match = /^(\d{4})(\d{2})(\d{2})-(\d{2})(\d{2})(\d{2})$/.exec(text)
  if (!match) return null
  const [, y, mo, d, h, mi, se] = match
  return new Date(Number(y), Number(mo) - 1, Number(d), Number(h), Number(mi), Number(se)).getTime()
}

/**
 * Keep one WB record to the fields the panel actually draws.
 * A running record gets `elapsedMs` because its `seconds` only lands on finish —
 * without it the card would sit frozen at 0s while the run is very much alive.
 */
export function normalizeWbRun(run, now) {
  if (!run || typeof run !== 'object') return null
  const id = typeof run.id === 'string' ? run.id : ''
  if (!id) return null
  const phase = run.phase === 'running' ? 'running' : 'history'
  const state = phase === 'running' ? 'running' : String(run.state || 'stale')
  const num = (value) => (Number.isFinite(Number(value)) ? Number(value) : null)
  const startedAt = String(run.startedAt || '').slice(0, 20)
  const started = wbStamp(startedAt)
  const elapsedMs =
    phase === 'running' && started ? Math.max(0, Number(now || Date.now()) - started) : null
  return {
    id,
    title: String(run.title || id).trim().slice(0, 160),
    phase,
    state: WB_STATE_LABEL[state] ? state : 'stale',
    model: String(run.model || '').slice(0, 40),
    seconds: num(run.seconds),
    rounds: num(run.rounds),
    inTok: num(run.inTok),
    outTok: num(run.outTok),
    startedAt,
    elapsedMs,
  }
}

/** Shape the panel gets from `/wb`, whether or not the service is around. */
export function wbPayload(runningRuns, historyRuns, meta) {
  const list = (value) => (Array.isArray(value) ? value : [])
  const now = Date.now()
  const running = list(runningRuns).map((run) => normalizeWbRun(run, now)).filter(Boolean)
  const history = list(historyRuns).map((run) => normalizeWbRun(run, now)).filter(Boolean)
  const tokens = history.reduce((sum, run) => sum + (run.inTok || 0) + (run.outTok || 0), 0)
  const extra = meta && typeof meta === 'object' ? meta : {}
  return {
    available: true,
    running,
    history,
    tokens,
    historyTotal: Number.isFinite(Number(extra.historyTotal)) ? Number(extra.historyTotal) : history.length,
    historyMore: extra.historyMore === true,
    historyCursor: String(extra.historyCursor || ''),
  }
}

/** The "no service" answer, so the client can hide the column instead of guessing. */
export const wbUnavailable = (reason) => ({
  available: false,
  reason: String(reason || '没有可用的 workbuddy 服务'),
  running: [],
  history: [],
  tokens: 0,
})

/**
 * Judge one running turn from the last few samples.
 *
 * Two shapes count as "stuck":
 *
 * - `flat`  the number has not moved for STALL_SAMPLES rounds — the cheap one,
 *           and the one a real deadlock usually shows;
 * - `retry` the number keeps moving but keeps turning around. A turn that
 *           fails, retries and re-estimates swings 45 → 72 → 45 without ever
 *           finishing, so "flat" alone never fires on the case people
 *           actually complain about. Counting direction changes inside a
 *           window catches it without reading the note at all.
 *
 * Failure words stay out of the decision: a model that says "tests pass"
 * would launder the loop, and "still failing" may just be the first attempt.
 */
export function trackStall(window, at) {
  const samples = Array.isArray(window) ? window.filter((item) => item && Number.isFinite(Number(item.p))) : []
  if (samples.length < 2) return { stall: null, flat: 0, since: 0 }

  const points = samples.map((item) => Number(item.p))
  const steps = points.slice(1).map((value, index) => value - points[index])

  // Trailing streak of rounds that did not really move.
  let flat = 0
  for (let index = steps.length - 1; index >= 0; index -= 1) {
    if (Math.abs(steps[index]) > STALL_FLAT) break
    flat += 1
  }

  // Direction changes: +7 +10 -27 +5 -5 +5 +22 turns around four times.
  let turns = 0
  let lastSign = 0
  for (const step of steps) {
    const sign = Math.abs(step) <= STALL_FLAT ? 0 : Math.sign(step)
    if (sign === 0) continue
    if (lastSign !== 0 && sign !== lastSign) turns += 1
    lastSign = sign
  }

  const churn = steps.reduce((sum, step) => sum + Math.abs(step), 0)
  const text = samples.map((item) => String(item.note || "")).join(" ").toLowerCase()
  const failure = FAILURE_HINTS.filter((hint) => text.includes(hint))
  const note = String((samples[samples.length - 1] || {}).note || "")
  const since = Number((samples[0] || {}).at) || Number(at) || Date.now()

  const flatLevel = flat >= STALL_STUCK ? "stuck" : flat >= STALL_SAMPLES ? "warn" : ""
  const zigzag = turns >= LOOP_WARN && churn >= LOOP_CHURN
  const loopLevel = !zigzag ? "" : turns >= LOOP_STUCK && churn >= LOOP_CHURN_STUCK ? "stuck" : "warn"

  const rank = { "": 0, warn: 1, stuck: 2 }
  const level = rank[loopLevel] >= rank[flatLevel] ? loopLevel : flatLevel
  const reason = rank[loopLevel] >= rank[flatLevel] ? "retry" : "flat"
  if (!level) return { stall: null, flat, since: Date.now() }

  return {
    flat,
    since,
    stall: {
      level,
      reason,
      count: reason === "retry" ? turns : flat,
      churn,
      turns,
      since,
      note,
      failure: failure.length > 0,
    },
  }
}

export const name = 'dsh-session-progress'
export const inject = ['sessions']

/** Bounds for the numeric knobs; anything outside is clamped, not rejected. */
const LIMITS = {
  intervalMs: [5000, 3600000],
  interjectDelayMs: [500, 30000],
  firstDelayMs: [0, 120000],
  maxSessions: [1, 10],
  maxContextChars: [1000, 40000],
  timeoutMs: [5000, 120000],
  seedP: [0, 90],
}

function clampNumber(value, min, max, fallback) {
  const number = Number(value)
  if (!Number.isFinite(number)) return fallback
  return Math.min(max, Math.max(min, Math.round(number)))
}

/** Merge a partial config onto `base`, coercing and clamping every field. */
function sanitizeConfig(input, base) {
  const out = { ...base }
  if (!input || typeof input !== 'object') return out
  if (typeof input.enabled === 'boolean') out.enabled = input.enabled
  for (const key of ['provider', 'model', 'reasoningEffort']) {
    const value = input[key]
    if (typeof value === 'string' && value.trim()) out[key] = value.trim()
  }
  for (const [key, [min, max]] of Object.entries(LIMITS)) {
    if (input[key] !== undefined) out[key] = clampNumber(input[key], min, max, out[key])
  }
  if (typeof input.color === 'string' && /^#[0-9a-fA-F]{6}$/.test(input.color.trim())) {
    out.color = input.color.trim().toUpperCase()
  }
  if (input.opacity !== undefined) {
    const opacity = Number(input.opacity)
    if (Number.isFinite(opacity)) out.opacity = Math.min(1, Math.max(0.05, Math.round(opacity * 100) / 100))
  }
  if (typeof input.style === 'string' && LOOK_STYLES.includes(input.style)) out.style = input.style
  if (typeof input.rainbow === 'boolean') out.rainbow = input.rainbow
  if (typeof input.flow === 'boolean') out.flow = input.flow
  if (typeof input.flowSpeed === 'string' && FLOW_SPEEDS.includes(input.flowSpeed)) {
    out.flowSpeed = input.flowSpeed
  }
  if (typeof input.flowQuality === 'string' && FLOW_QUALITIES.includes(input.flowQuality)) {
    out.flowQuality = input.flowQuality
  }
  if (typeof input.panelStyle === 'string' && PANEL_STYLES.includes(input.panelStyle)) {
    out.panelStyle = input.panelStyle
  }
  if (typeof input.widget === 'boolean') out.widget = input.widget
  if (typeof input.widgetPath === 'string') out.widgetPath = input.widgetPath.trim()
  return out
}

function readConfigFile() {
  try {
    return JSON.parse(fs.readFileSync(STATE_FILE, 'utf8'))
  } catch {
    return null
  }
}

function writeConfigFile(cfg) {
  try {
    fs.mkdirSync(path.dirname(STATE_FILE), { recursive: true })
    fs.writeFileSync(STATE_FILE, `${JSON.stringify(cfg, null, 2)}\n`, 'utf8')
    return true
  } catch (error) {
    console.error('[dsh-session-progress] cannot persist config:', error?.message ?? error)
    return false
  }
}

/**
 * Every entry the plugin ever sampled, with `phase` telling live from closed.
 * A turn the process died inside is reloaded as `interrupted`, so the next
 * turn of the same session can pick the number back up.
 */
function readLogFile() {
  try {
    const data = JSON.parse(fs.readFileSync(LOG_FILE, 'utf8'))
    const entries = Array.isArray(data) ? data : data && data.entries
    return Array.isArray(entries) ? entries.filter((entry) => entry && entry.sessionId) : []
  } catch {
    return []
  }
}

/**
 * The history column pages through closed rows instead of trimming them.
 *
 * 0.20.1 shipped a trimmed row (eight fields) to make the first paint cheap.
 * That broke the detail panel: it renders `ms`, `model`, `effort`, `tokens` and
 * `raw`, so every expanded row showed "0s" and an empty body. A page is the
 * honest fix -- keep the row whole, send forty of them.
 */
export const HISTORY_PAGE = 40

/** Rows on disk carry a clipped `raw`: the history column only needs `note`. */
function slimEntry(entry) {
  if (!entry || typeof entry.raw !== 'string' || entry.raw.length <= RAW_IN_FILE) return entry
  return { ...entry, raw: entry.raw.slice(0, RAW_IN_FILE) }
}

/**
 * Write beside the target and rename over it. A reader (the desktop widget)
 * polls this file every second; `writeFileSync` in place let it parse a half
 * written JSON and blank the window for a frame.
 */
function writeFileAtomic(file, text) {
  const temp = `${file}.tmp-${process.pid}`
  try {
    fs.mkdirSync(path.dirname(file), { recursive: true })
    fs.writeFileSync(temp, text, 'utf8')
    fs.renameSync(temp, file)
    return true
  } catch (error) {
    try {
      fs.rmSync(temp, { force: true })
    } catch {
      /* nothing left to clean */
    }
    console.error('[dsh-session-progress] cannot persist:', error?.message ?? error)
    return false
  }
}

function writeLogFile(entries) {
  return writeFileAtomic(
    LOG_FILE,
    `${JSON.stringify({ version: 1, savedAt: new Date().toISOString(), entries: entries.map(slimEntry) })}
`,
  )
}

/**
 * Every place the desktop widget may live, in priority order.
 * `here` is the package's lib/ directory, so `..` is the package root.
 */
export function widgetCandidates(cfg, here = path.dirname(fileURLToPath(import.meta.url))) {
  return [
    cfg?.widgetPath,
    process.env.DSP_WIDGET_EXE,
    path.join(os.homedir(), '.dsh', 'widgets', 'DSHProgressWidget.exe'),
    path.resolve(here, '..', 'widget', 'DSHProgressWidget.exe'),
    path.resolve(here, '..', '..', 'ds-progress-widget', 'app', 'DSHProgressWidget.exe'),
  ].filter((item) => typeof item === 'string' && item.trim().length > 0)
}

/** Where the desktop widget lives, if it is installed. */
export function resolveWidgetExe(cfg, candidates = widgetCandidates(cfg)) {
  if (process.platform !== 'win32') return ''
  for (const candidate of candidates) {
    try {
      if (fs.statSync(candidate).isFile()) return candidate
    } catch {
      /* try the next one */
    }
  }
  return ''
}

/** Last known percentage of a session's newest closed or interrupted turn. */
export function resumeSeed(entries, sessionId) {
  for (let index = entries.length - 1; index >= 0; index -= 1) {
    const entry = entries[index]
    if (entry.sessionId !== sessionId) continue
    if (entry.phase !== 'closed') continue
    if (entry.outcome !== 'interrupted') continue
    const value = Number(entry.p)
    if (Number.isFinite(value)) return Math.max(0, Math.min(95, Math.round(value)))
  }
  return 0
}

function readJsonBody(req, limit = 64 * 1024) {
  return new Promise((resolve, reject) => {
    let size = 0
    const chunks = []
    req.on('data', (chunk) => {
      size += chunk.length
      if (size > limit) {
        reject(new Error('body too large'))
        req.destroy()
        return
      }
      chunks.push(chunk)
    })
    req.on('end', () => {
      const text = Buffer.concat(chunks).toString('utf8').trim()
      if (!text) {
        resolve({})
        return
      }
      try {
        resolve(JSON.parse(text))
      } catch (error) {
        reject(error)
      }
    })
    req.on('error', reject)
  })
}

/** Effort ids of a model, from either `{id}` objects or plain strings. */
function effortIds(model) {
  const efforts = model?.reasoning?.efforts
  if (!Array.isArray(efforts)) return []
  return efforts.map((item) => String(typeof item === 'string' ? item : (item?.id ?? ''))).filter(Boolean)
}

function idOf(item, ...keys) {
  if (typeof item === 'string') return item
  for (const key of keys) {
    const value = item?.[key]
    if (typeof value === 'string' && value) return value
  }
  return ''
}

function isLocalRequest(req) {
  if (!['127.0.0.1', '::1', '::ffff:127.0.0.1'].includes(req.socket?.remoteAddress)) return false
  if (req.headers?.host) {
    try {
      const host = new URL(`http://${req.headers.host}`)
      if (host.username || host.password) return false
      if (!['127.0.0.1', 'localhost', '[::1]'].includes(host.hostname)) return false
    } catch {
      return false
    }
  }
  if (!req.headers?.origin) return true
  try {
    const origin = new URL(req.headers.origin)
    return ['http:', 'https:'].includes(origin.protocol) && origin.host === req.headers.host
  } catch {
    return false
  }
}

function jsonResponse(res, status, body) {
  const payload = JSON.stringify(body)
  res.writeHead(status, {
    'content-type': 'application/json; charset=utf-8',
    'cache-control': 'no-store',
    'content-length': Buffer.byteLength(payload),
  })
  res.end(payload)
}

/**
 * One tool call as a single line.
 *
 * The command matters more than the tool's name: the old context printed only
 * `[调用工具 bash]`, so the judge could see *that* something ran but never
 * *what* — which is most of the evidence for "is this turn progressing".
 */
function toolLine(block) {
  const args = block?.arguments
  const raw =
    typeof args === 'string' ? args : args && typeof args === 'object' ? JSON.stringify(args) : ''
  const detail = raw ? clip(raw, 220) : ''
  return detail ? `[调用工具 ${block?.name ?? '?'}] ${detail}` : `[调用工具 ${block?.name ?? '?'}]`
}

/** Flatten one message's content to plain text, tolerating both known shapes. */
function textOf(message) {
  const content = message?.content
  if (typeof content === 'string') return content
  if (!Array.isArray(content)) return ''
  const out = []
  for (const block of content) {
    if (!block || typeof block !== 'object') continue
    if (block.type === 'text' && typeof block.text === 'string') out.push(block.text)
    else if (block.type === 'tool-call') out.push(toolLine(block))
    else if (block.type === 'image') out.push('[图片]')
    else if (block.type === 'file') out.push('[文件]')
  }
  return out.join(' ')
}

function clip(text, limit) {
  const value = String(text ?? '').replace(/\s+/g, ' ').trim()
  return value.length > limit ? `${value.slice(0, limit)}…` : value
}

/** How much of the opening ask survives when the activity has to be clipped. */
const CONTEXT_ASK = 900

/** Tool names as `name` -> count, most frequent first, capped. */
function topTools(names, limit = 5) {
  const seen = new Map()
  for (const name of names) seen.set(name, (seen.get(name) || 0) + 1)
  return [...seen.entries()]
    .sort((left, right) => right[1] - left[1])
    .slice(0, limit)
    .map(([name, count]) => (count > 1 ? `${name}×${count}` : name))
}

/**
 * A message the human actually typed.
 *
 * `role: 'user'` on its own is not enough: the host records system prompts, the
 * skill catalog and agent instructions as user messages too. Picking one of
 * those as 「本轮目标」 made the judge score the work against boilerplate, which
 * is why an almost-finished turn used to come back at ten percent.
 */
const isUserAsk = (message) =>
  message?.role === 'user' && (message?.source?.kind ?? 'user') === 'user'

const FAILURE_TEXT = /(\berror\b|exception|traceback|失败|报错|not found|exit code [1-9])/i

/**
 * The numbers a judge cannot infer from prose: how long the turn has been
 * running, how much tool work it has done, and whether the last tool came back
 * looking broken. Without these the model reads a paused-looking paragraph and
 * answers 「等用户」 while the turn is in fact hammering a shell.
 */
function describeTurn(rest, startedAt, now) {
  const calls = []
  let lastToolText = ''
  for (const message of rest) {
    if (!Array.isArray(message?.content)) continue
    for (const block of message.content) {
      if (block?.type === 'tool-call') calls.push(String(block.name || '?'))
    }
    if (message?.role === 'tool') lastToolText = clip(textOf(message), 400)
  }
  const started = Number(startedAt) || 0
  const spent = started > 0 ? Math.max(0, Math.round((now - started) / 1000)) : 0
  const parts = []
  if (started > 0) parts.push(`本轮已进行 ${Math.floor(spent / 60)} 分 ${spent % 60} 秒`)
  parts.push(
    calls.length > 0 ? `已调用工具 ${calls.length} 次（${topTools(calls).join('、')}）` : '还没有调用工具',
  )
  // One more signal the prose hides: a step that answers in text only, with no
  // further tool call, is almost always the closing answer.
  let closing = false
  for (let i = rest.length - 1; i >= 0; i -= 1) {
    const message = rest[i]
    if (message?.role === 'tool') break
    if (message?.role === 'assistant') {
      const hasCall =
        Array.isArray(message.content) &&
        message.content.some((block) => block?.type === 'tool-call')
      closing = !hasCall && String(textOf(message) || '').trim().length > 0
      break
    }
  }
  if (closing) parts.push("最近一步只有文字、没有再调用工具（通常是在收尾）")
  if (lastToolText) {
    parts.push(
      FAILURE_TEXT.test(lastToolText)
        ? '最近一次工具结果里带着报错字样'
        : '最近一次工具结果没有明显的报错字样',
    )
  }
  return parts.join('；')
}

/**
 * Build the sampler context: the ask that opened this turn, a digest of what
 * has happened since, and the most recent activity.
 *
 * The old version clipped the *tail* of the whole transcript. That is right for
 * "what happened lately" and wrong for "what was I asked to do": on a long turn
 * the request was the first thing thrown away, so the judge scored the work
 * against a goal it could no longer read. Now the ask is kept aside and only
 * the activity is clipped.
 */
function buildContext(session, maxChars, startedAt, now = Date.now()) {
  const messages = session?.deriveMessages?.()
  if (!Array.isArray(messages) || messages.length === 0) return null

  let start = -1
  for (let i = messages.length - 1; i >= 0; i -= 1) {
    if (isUserAsk(messages[i])) {
      start = i
      break
    }
  }
  const turn = (start >= 0 ? messages.slice(start) : messages.slice(-6)).filter(
    (message) => message?.role !== 'system' && message?.role !== 'developer',
  )
  if (turn.length === 0) return null

  const askIndex = turn.findIndex((message) => isUserAsk(message))
  const ask = askIndex >= 0 ? clip(textOf(turn[askIndex]), CONTEXT_ASK) : ''
  const rest = askIndex >= 0 ? turn.slice(askIndex + 1) : turn
  const stats = describeTurn(rest, startedAt, now)

  const lines = []
  for (const message of rest) {
    if (message?.role === 'user' && !isUserAsk(message)) continue
    const text = clip(textOf(message), 700)
    if (!text) continue
    const label = message.role === 'user' ? '用户' : message.role === 'assistant' ? '助手' : '工具'
    lines.push(`${label}: ${text}`)
  }

  const head = [ask ? `【本轮目标】${ask}` : '', `【进行情况】${stats}`].filter(Boolean).join('\n')
  const room = Math.max(0, maxChars - head.length - 24)
  let body = lines.join('\n')
  if (room <= 1) body = ''
  else if (body.length > room) body = `…${body.slice(-(room - 1))}`
  const text = [head, body ? `【最近记录】\n${body}` : ''].filter(Boolean).join('\n\n')
  return { text, stats }
}

function parseProgress(text) {
  const body = String(text ?? '')
  const match = /\{[\s\S]*?\}/.exec(body)
  if (!match) {
    // The reply can be cut mid-string while the opening fields are already
    // there. The number arrived intact, so take it rather than throwing the
    // whole sample away; the note is optional.
    const partial = /"p"\s*:\s*(\d{1,3})/.exec(body)
    if (!partial) return null
    const partialNote = /"note"\s*:\s*"([^"]*)/.exec(body)
    return {
      p: Math.max(0, Math.min(100, Number(partial[1]))),
      note: partialNote ? clip(partialNote[1], 40) : '',
      partial: true,
    }
  }
  try {
    const parsed = JSON.parse(match[0])
    const p = Number(parsed?.p)
    if (!Number.isFinite(p)) return null
    const note = typeof parsed?.note === 'string' ? clip(parsed.note, 40) : ''
    return { p: Math.max(0, Math.min(100, p)), note }
  } catch {
    return null
  }
}

const EFFORT_RANK = {
  off: 0,
  none: 0,
  minimal: 1,
  low: 2,
  medium: 3,
  standard: 3,
  high: 4,
  xhigh: 5,
  max: 6,
}

/** The offered effort closest to `requested`, by thinking depth. */
function closestEffort(requested, offered) {
  const target = EFFORT_RANK[String(requested)] ?? 99
  let best = offered[0]
  let bestGap = Number.POSITIVE_INFINITY
  for (const id of offered) {
    const gap = Math.abs((EFFORT_RANK[String(id)] ?? 99) - target)
    if (gap < bestGap) {
      bestGap = gap
      best = id
    }
  }
  return best
}

/** The latest `session/title` event of a session, or '' when it has none. */
/**
 * Token counts straight from the adapter. `inputTokens` excludes cache reads
 * on some providers and includes them on others, so the adapter's own
 * `totalTokens` wins when present; otherwise sum every bucket we were given.
 */
function normalizeUsage(usage) {
  if (!usage || typeof usage !== 'object') return null
  const count = (value) => (Number.isFinite(value) && value > 0 ? Math.round(value) : 0)
  const input = count(usage.inputTokens)
  const output = count(usage.outputTokens)
  const cacheRead = count(usage.cacheReadTokens)
  const cacheWrite = count(usage.cacheWriteTokens)
  const total = count(usage.totalTokens) || input + output + cacheRead + cacheWrite
  if (total === 0) return null
  return { input, output, cacheRead, cacheWrite, total }
}

/** Sum the usage of every recorded sample (unpaged, the whole ring buffer). */
function sumTokens(entries) {
  const total = { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0, samples: 0 }
  for (const entry of entries) {
    const usage = entry?.tokens
    if (!usage) continue
    total.input += usage.input
    total.output += usage.output
    total.cacheRead += usage.cacheRead
    total.cacheWrite += usage.cacheWrite
    total.total += usage.total
    total.samples += 1
  }
  return total
}

/**
 * Titles are looked up once per (session, seq): scanning `ownEvents()` of a
 * long session is linear, and every sample would repeat it.
 */
const titleCache = new Map()

function titleOf(session) {
  const key = typeof session?.id === 'string' ? session.id : ''
  const seq = Number(session?.seq)
  // Without a sequence number there is no way to tell a stale entry from a
  // fresh one, so such sessions are never cached.
  const cacheable = Boolean(key) && Number.isFinite(seq)
  if (cacheable) {
    const hit = titleCache.get(key)
    if (hit && hit.seq === seq) return hit.title
  }
  let title = ''
  try {
    const events = typeof session?.ownEvents === 'function' ? session.ownEvents() : []
    for (let index = events.length - 1; index >= 0; index -= 1) {
      const event = events[index]
      if (!event || event.type !== 'session/title') continue
      const value = event.data?.title
      if (typeof value === 'string' && value.trim()) {
        title = value.trim().slice(0, 80)
        break
      }
    }
  } catch {
    /* a title is nice-to-have, never fatal */
  }
  if (cacheable) {
    if (titleCache.size > 200) titleCache.clear()
    titleCache.set(key, { seq, title })
  }
  return title
}

/**
 * The name shown for a session in the log: the session title when it has one,
 * otherwise the opening request (a brand-new session is not auto-titled yet
 * when the first sample runs), and only then a short id.
 */
function labelOf(session) {
  const title = titleOf(session)
  if (title) return title
  try {
    const events = typeof session?.ownEvents === 'function' ? session.ownEvents() : []
    for (const event of events) {
      if (!event || event.type !== 'user/message') continue
      const text = clip(textOf(event.data ?? {}), 40)
      if (text) return text
    }
  } catch {
    /* fall through to the id */
  }
  const id = typeof session?.id === 'string' ? session.id : ''
  return id.replace(/^session-/, '').slice(0, 8)
}


/**
 * Model-name hints that usually mean "cheap and fast", with a preference rank
 * (lower wins): a `mini` beats a `turbo`, because `turbo` is often still large.
 */
const CHEAP_HINTS = [
  ['mini', 0],
  ['lite', 0],
  ['small', 0],
  ['nano', 0],
  ['haiku', 0],
  ['flash', 1],
  ['fast', 1],
  ['instant', 1],
  ['turbo', 2],
]

/** Best (lowest) cheap-hint rank in a model id; Infinity when it has none. */
function cheapRank(modelId) {
  const text = String(modelId || '').toLowerCase()
  let best = Number.POSITIVE_INFINITY
  for (const [hint, rank] of CHEAP_HINTS) {
    if (text.includes(hint) && rank < best) best = rank
  }
  return best
}

/** Prefer a cheap model when the configured one does not exist on this machine. */
function pickRoute(models) {
  if (!Array.isArray(models) || models.length === 0) return null
  let best = null
  let bestRank = Number.POSITIVE_INFINITY
  for (const item of models) {
    const rank = cheapRank(item.model)
    if (rank < bestRank) {
      bestRank = rank
      best = item
    }
  }
  return best || models[0]
}

export function apply(ctx, config) {
  // patch file < preferred, then the UI overrides persisted in STATE_FILE
  const cfg = sanitizeConfig(readConfigFile(), sanitizeConfig(config, DEFAULT_CONFIG))

  // The desktop widget is a separate process: it reads the same two files and
  // exits when this process does. Tests point DSP_STATE_FILE elsewhere and must
  // never pop a window, so the whole block is opt-in by environment.
  let widgetChild = null
  let beatTimer = null
  const touchBeat = () => {
    writeFileAtomic(BEAT_FILE, `${JSON.stringify({ pid: process.pid, at: Date.now() })}\n`)
  }
  ctx.effect(() => {
    if (!cfg.widget || process.env.DSP_NO_WIDGET) return () => {}
    // Write the beacon before the child starts: the widget reads it at boot.
    touchBeat()
    beatTimer = setInterval(touchBeat, 5000)
    if (typeof beatTimer.unref === 'function') beatTimer.unref()
    const exe = resolveWidgetExe(cfg)
    if (!exe) return () => {
      clearInterval(beatTimer)
      beatTimer = null
    }
    try {
      widgetChild = spawn(
        exe,
        ['--data', LOG_FILE, '--config', STATE_FILE, '--parent-pid', String(process.pid)],
        { stdio: 'ignore', windowsHide: true },
      )
      widgetChild.on('error', (error) => {
        console.error('[dsh-session-progress] widget failed to start:', error?.message ?? error)
        widgetChild = null
      })
      widgetChild.on('exit', () => {
        widgetChild = null
      })
      widgetChild.unref()
    } catch (error) {
      console.error('[dsh-session-progress] widget failed to start:', error?.message ?? error)
      widgetChild = null
    }
    return () => {
      clearInterval(beatTimer)
      beatTimer = null
      try {
        fs.rmSync(BEAT_FILE, { force: true })
      } catch {
        /* the next DSH run overwrites it anyway */
      }
      const child = widgetChild
      widgetChild = null
      if (!child) return
      try {
        child.kill()
      } catch {
        /* it may have exited on its own */
      }
    }
  }, 'dsh-session-progress: desktop widget')

  /** @type {Set<any>} */
  const clients = new Set()
  /** @type {Map<string, {id: string, p: number, o: number, note: string, samples: number}>} */
  const state = new Map()
  /** @type {Set<string>} */
  const running = new Set()
  /** @type {Map<string, any>} */
  const timers = new Map()
  /** @type {Map<string, any>} */
  const fades = new Map()
  /**
   * Every sample this machine has seen: live turns are `phase: 'active'`,
   * finished or interrupted turns are `phase: 'closed'`. Reloaded on boot so
   * the history column survives a restart.
   */
  const log = readLogFile()
  /** @type {Map<string, number>} */
  const turns = new Map()
  /** sessionId -> percentage its interrupted turn had reached. */
  const resumeP = new Map()

  // A turn that was still active when the process died never finished: mark it
  // interrupted, so it lands in the history column and the session's next turn
  // continues from where it stopped.
  for (const entry of log) {
    if (entry.phase === 'active') {
      entry.phase = 'closed'
      entry.outcome = 'interrupted'
    }
    const turn = Number(entry.turn)
    if (Number.isFinite(turn) && turn > 0) {
      turns.set(entry.sessionId, Math.max(turns.get(entry.sessionId) ?? 0, turn))
    }
  }
  for (const id of new Set(log.map((entry) => entry.sessionId))) {
    const seed = resumeSeed(log, id)
    if (seed > 0) resumeP.set(id, seed)
  }

  let effectiveEffort = cfg.reasoningEffort
  let effortProbed = false
  /** @type {string[]} reasoning efforts the model actually advertises */
  let offeredEfforts = []
  /** True once we know the configured route exists (or adopted a real one). */
  let routeResolved = false
  /** True when the configured route was missing and we swapped in another. */
  let routeFallback = false
  /** Warn about an empty catalog once, not on every sample. */
  let warnedNoCatalog = false
  /** When the current turn of each session started; used by the context digest. */
  const turnStartedAt = new Map()

  const frame = () => ({
    limit: Math.max(1, Math.min(10, Number(cfg.maxSessions) || 1)),
    type: 'progress',
    sessions: [...state.values()]
      .sort((a, b) => (Number(b && b.at) || 0) - (Number(a && a.at) || 0))
      .slice(0, Math.max(1, Math.min(10, Number(cfg.maxSessions) || 1)))
      .map((entry) => ({
        id: entry.id,
        p: entry.p,
        o: entry.o,
        note: entry.note || '',
        // Loop detection travels with the band so the log can shout without
        // waiting for the next poll of /log.
        stall: entry.stall || null,
      })),
    // The look travels with every frame so a settings change repaints even if
    // no settings card is open, and a fresh client paints correctly at once.
    look: {
        color: cfg.color,
        opacity: cfg.opacity,
        style: cfg.style,
        flow: cfg.flow,
        flowSpeed: cfg.flowSpeed,
        flowQuality: cfg.flowQuality,
        rainbow: cfg.rainbow === true,
        panelStyle: cfg.panelStyle,
      },
  })

  /** Serialized once per paint tick, not once per connected client. */
  const frameText = () => JSON.stringify(frame())

  let lastFrameText = ''
  let lastFrameAt = 0

  const writeFrame = (res, text) => {
    try {
      res.write(`data: ${text}\n\n`)
      return true
    } catch {
      clients.delete(res)
      return false
    }
  }

  /** A new subscriber gets the current frame even if nothing changed since. */
  const push = (res) => {
    const text = frameText()
    // Remember it: the next tick must not mistake this frame for a change.
    lastFrameText = text
    lastFrameAt = Date.now()
    writeFrame(res, text)
  }

  /**
   * Idle sessions produce identical frames every two seconds. Skip those: the
   * client would only rewrite the same stylesheet. An idle stream still gets a
   * comment ping so nothing between the two ends decides it is dead.
   */
  const broadcast = () => {
    if (clients.size === 0) return
    const text = frameText()
    const now = Date.now()
    if (text === lastFrameText) {
      if (now - lastFrameAt < IDLE_PING_MS) return
      lastFrameAt = now
      for (const res of [...clients]) {
        try {
          res.write(': ping\n\n')
        } catch {
          clients.delete(res)
        }
      }
      return
    }
    lastFrameText = text
    lastFrameAt = now
    for (const res of [...clients]) writeFrame(res, text)
  }

  // ---- log version --------------------------------------------------------
  // `/log?since=N` answers `unchanged` when nothing moved, so a 3 s poll costs
  // a few dozen bytes instead of re-sending the whole history.
  // Diagnostics for "the panel looks frozen": how many times the endpoint was
  // hit, and what each connected client says it has applied. Without this we
  // cannot tell a stopped poll loop from a stopped sampler.
  let logHits = 0
  let logHitAt = 0
  const logApply = new Map()

  let logVersion = 0
  const bumpLog = () => {
    logVersion += 1
  }

  /** Keep the newest HISTORY_LIMIT closed turns; live turns are never pruned. */
  const prune = () => {
    let closed = 0
    for (const entry of log) if (entry.phase === 'closed') closed += 1
    for (let index = 0; index < log.length && closed > HISTORY_LIMIT; ) {
      if (log[index].phase === 'closed') {
        log.splice(index, 1)
        closed -= 1
      } else {
        index += 1
      }
    }
  }

  let persistTimer = null
  /** Debounced: a sampling burst should not rewrite the file five times. */
  const persist = () => {
    if (persistTimer) return
    persistTimer = setTimeout(() => {
      persistTimer = null
      writeLogFile(log)
    }, 1200)
    if (typeof persistTimer?.unref === 'function') persistTimer.unref()
  }

  const record = (entry) => {
    log.push({ turn: 0, phase: 'active', outcome: '', ...entry })
    prune()
    persist()
    bumpLog()
  }

  /**
   * Freeze one turn's live samples. `outcome` is `completed` when the durable
   * `turn/end` closed it, `interrupted` when a new turn started on top of it or
   * the process restarted mid-turn -- the two cases the history column must
   * tell apart, because only the interrupted one is resumable.
   */
  const closeTurn = (id, outcome) => {
    let touched = 0
    for (const entry of log) {
      if (entry.sessionId !== id || entry.phase !== 'active') continue
      entry.phase = 'closed'
      entry.outcome = outcome
      touched += 1
    }
    if (touched > 0) {
      console.log(`[dsh-session-progress] ${id} closed ${touched} sample(s) as ${outcome}`)
      // An interrupted turn leaves its last number behind as the resume point,
      // so the next turn continues instead of restarting from zero.
      if (outcome === 'interrupted') {
        const seed = resumeSeed(log, id)
        if (seed > 0) resumeP.set(id, seed)
      }
      persist()
      bumpLog()
    }
    return touched
  }

  // ---- who is running ----------------------------------------------------
  // The durable turn boundary is the truth: `turn/start` opens the turn the
  // band describes and `turn/end` closes it. The two status events are only a
  // safety net for sessions whose log we did not observe from the start.
  const markRunning = (id, isRunning, source) => {
    const key = String(id ?? '')
    if (!key) return
    if (isRunning) {
      if (running.has(key)) return
      running.add(key)
      onTurnStart(key, source)
    } else if (running.delete(key)) {
      onTurnEnd(key, source)
    }
  }

  const clearTimer = (id) => {
    const timer = timers.get(id)
    if (timer) {
      clearTimeout(timer)
      timers.delete(id)
    }
    const fade = fades.get(id)
    if (fade) {
      clearTimeout(fade)
      fades.delete(id)
    }
  }

  const onTurnStart = (id, source) => {
    clearTimer(id)
    turnStartedAt.set(id, Date.now())
    // Anything still 'active' for this session belongs to a turn that never
    // closed (crash, or a new turn layered on top): keep it as history.
    closeTurn(id, 'interrupted')
    const turn = (turns.get(id) ?? 0) + 1
    turns.set(id, turn)
    const seed = resumeP.get(id) ?? 0
    const entry = state.get(id)
    if (entry) {
      // Resuming: start where the interrupted turn stopped instead of at zero.
      entry.p = seed
      entry.note = ''
      entry.samples = 0
      entry.o = seed > 0 ? cfg.opacity : entry.o
      entry.replan = false
      entry.resumed = seed > 0
      // A new turn is a new job: an old stall verdict says nothing about it.
      entry.flat = 0
      entry.flatSince = 0
      entry.window = []
      entry.stall = null
      entry.stallLogged = ''
    }
    if (seed > 0) {
      console.log(`[dsh-session-progress] ${id} resumes turn ${turn} at ${seed}%`)
      resumeP.delete(id)
    }
    sampledAt.delete(id)
    console.log(`[dsh-session-progress] ${id} turn start (${source})`)
    schedule(id, cfg.firstDelayMs)
    broadcast()
  }

  const onTurnEnd = (id, source) => {
    clearTimer(id)
    turnStartedAt.delete(id)
    const entry = state.get(id)
    closeTurn(id, 'completed')
    console.log(`[dsh-session-progress] ${id} turn end (${source})`)
    if (!entry) {
      scheduleFadeOut(id)
      return
    }
    entry.p = 100
    entry.o = cfg.opacity
    broadcast()
    scheduleFadeOut(id)
  }

  /** 100% for a beat, then fade to transparent, then drop the rule. */
  const scheduleFadeOut = (id) => {
    clearTimer(id)
    const fade = setTimeout(() => {
      fades.delete(id)
      const entry = state.get(id)
      if (!entry) return
      entry.o = 0
      broadcast()
      const drop = setTimeout(() => {
        state.delete(id)
        broadcast()
      }, 420)
      if (typeof drop?.unref === 'function') drop.unref()
      fades.set(id, drop)
    }, 700)
    if (typeof fade?.unref === 'function') fade.unref()
    fades.set(id, fade)
  }

  /**
   * A message landed while the turn was still running ("插嘴"). The remaining
   * work just changed, so the next estimate is allowed to revise the number
   * *downward* -- otherwise the monotonic clamp pins the bar at whatever it
   * said before the instruction arrived. We also sample soon instead of
   * waiting a whole interval, so the correction shows up while it matters.
   */
  const interject = (id, source) => {
    if (!id || !running.has(id)) return
    const entry = state.get(id)
    // Nothing painted yet: the upcoming first sample already sees the message.
    if (!entry) return
    if (!entry.replan) {
      entry.replan = true
      // The job just changed; whatever was "stuck" before may be irrelevant.
      entry.flat = 0
      entry.flatSince = 0
      entry.window = []
      entry.stall = null
      entry.revisedBy = source
      console.log(`[dsh-session-progress] ${id} interjection (${source}); next estimate may move back`)
    }
    schedule(id, Math.min(cfg.interjectDelayMs, cfg.intervalMs))
  }

  if (typeof ctx.on === 'function') {
    ctx.on('session/event', (session, event) => {
      const type = event?.type
      if (type === 'turn/start') {
        const id = session?.id
        // A durable turn/start always opens a NEW turn. When the session was
        // still marked running, the previous turn never got its turn/end (the
        // user stopped it, or the model died) -- close it as interrupted and
        // let the new turn resume from its number instead of silently
        // continuing to paint the old one.
        const opened = Number(event?.data?.turn) || 0
        if (id && running.has(id) && opened > (turns.get(id) ?? 0)) {
          onTurnStart(id, 'turn/start (reopened)')
        } else {
          markRunning(id, true, 'turn/start')
        }
      } else if (type === 'turn/end') markRunning(session?.id, false, 'turn/end')
      else if (type === 'user/message') {
        // Only a message the *user* typed is an interjection. The host also
        // records system prompts, the skill catalog and reminders as role:'user'
        // messages, so filtering on the role alone painted a 重估 badge on almost
        // every sample of a turn nobody had interrupted (see PROBLEMS P-27).
        const kind = event?.data?.source?.kind
        if (!kind || kind === 'user') interject(session?.id, 'user/message')
      }
    })
    ctx.on('api-session/status', (sessionId, isRunning) =>
      markRunning(sessionId, isRunning, 'api-session/status'),
    )
    ctx.on('agent/status', (payload) =>
      markRunning(payload?.agent?.id, payload?.status === 'running', 'agent/status'),
    )
    // The conversation was closed or reclaimed. There is no turn/end coming, and
    // routing this through onTurnEnd would record a killed turn as "completed",
    // so close it as interrupted ourselves.
    ctx.on('agent/disposed', (payload) => {
      const key = String(payload?.agent?.id ?? payload?.id ?? '')
      if (!key || !running.delete(key)) return
      clearTimer(key)
      closeTurn(key, 'interrupted')
      console.log(`[dsh-session-progress] ${key} disposed mid-turn; closing as interrupted`)
      broadcast()
    })
    // Queued the moment the user speaks, before the message is even delivered.
    ctx.on('agent/inbox/inserted', (payload) => {
      // Same rule as user/message: an instruction the host queued for itself
      // is not the user changing the job.
      const kind = payload?.message?.source?.kind
      if (kind && kind !== 'user') return
      interject(payload?.agent?.id, 'inbox')
    })
  }

  // ---- sampler ------------------------------------------------------------
  const trackCount = () => {
    let count = 0
    for (const id of running) if (state.has(id) || timers.has(id)) count += 1
    return count
  }

  /**
   * Keep at most `maxSessions` bands on screen, dropping the least recently
   * updated ones. Without this the cap was "whoever started first wins", so a
   * session you just opened could stay invisible behind an idle one.
   */
  const trimToLimit = (keepId) => {
    const cap = Math.max(1, Math.min(10, Number(cfg.maxSessions) || 1))
    if (state.size <= cap) return
    const ordered = [...state.entries()].sort((a, b) => {
      const at = (value) => Number(value && value.at) || 0
      return at(b[1]) - at(a[1])
    })
    let kept = 0
    for (const [id] of ordered) {
      if (id === keepId) {
        kept += 1
        continue
      }
      if (kept < cap) {
        kept += 1
        continue
      }
      state.delete(id)
      clearTimer(id)
    }
  }

  const schedule = (id, delay) => {
    clearTimer(id)
    if (!running.has(id)) return
    if (trackCount() > cfg.maxSessions && !state.has(id)) return
    const timer = setTimeout(() => {
      timers.delete(id)
      sample(id).catch((error) =>
        console.error('[dsh-session-progress] sampler failed:', error?.stack ?? error),
      )
    }, Math.max(0, delay))
    if (typeof timer?.unref === 'function') timer.unref()
    timers.set(id, timer)
  }

  /**
   * The effort ids the configured model really declares. Single source of
   * truth: the SAME catalog the settings dropdown shows (`listModels`), so
   * what you pick is what gets sent. `resolveModelInfo` is only a fallback —
   * it has been observed to advertise a different (smaller) set.
   */
  const declaredEfforts = async () => {
    try {
      const models = await describeModels()
      const hit = models.find((item) => item.provider === cfg.provider && item.model === cfg.model)
      if (hit && hit.efforts.length > 0) return hit.efforts
    } catch {
      /* fall through */
    }
    try {
      const info = await getLlm()?.resolveModelInfo?.(cfg.provider, cfg.model)
      return effortIds(info)
    } catch {
      return []
    }
  }

  const probeEffort = async (llm) => {
    if (effortProbed) return
    effortProbed = true
    const efforts = await declaredEfforts()
    offeredEfforts = efforts
    if (efforts.length === 0) {
      // The catalog was not readable yet; retry on the next sample instead of
      // freezing a wrong decision.
      effortProbed = false
      return
    }
    if (efforts.includes(cfg.reasoningEffort)) {
      effectiveEffort = cfg.reasoningEffort
      return
    }
    // Pick the CLOSEST offered effort, not the model's default: asking for
    // "off" must land on the least thinking that exists, never on "high".
    const fallback = closestEffort(cfg.reasoningEffort, efforts)
    console.log(
      `[dsh-session-progress] ${cfg.reasoningEffort} not offered by ${cfg.model} (offered: ${efforts.join(', ')}); using ${fallback}`,
    )
    effectiveEffort = fallback
    void llm
  }

  const findSession = (id) => {
    try {
      return ctx.sessions?.get?.(id) ?? null
    } catch {
      return null
    }
  }

  /**
   * One sample at a time per session. A slow or stuck call must not stack up
   * (the README promises "the next beat is skipped while the last one is out").
   */
  const busy = new Set()

  /**
   * The session sequence each id was last sampled at. A turn that has produced
   * no new events since the previous sample cannot have progressed; calling the
   * model again would spend tokens to be told the same number.
   */
  const sampledAt = new Map()
  let skippedIdle = 0

  const sample = async (id) => {
    if (!running.has(id)) return
    if (busy.has(id)) {
      schedule(id, 1500)
      return
    }
    const session = findSession(id)
    const entry = state.get(id)
    const seq = session && Number.isFinite(Number(session.seq)) ? Number(session.seq) : null
    // The memo is keyed on the turn *and* the sequence: a new turn is never
    // "idle" even when the sequence happens not to move (a restored session
    // keeps its seq, and a stubbed one may never move at all).
    const stamp = `${turns.get(id) ?? 0}:${seq === null ? 'x' : seq}`
    // Only skip when this turn already has an estimate and nothing moved.
    if (entry && seq !== null && sampledAt.get(id) === stamp && !entry.replan) {
      skippedIdle += 1
      schedule(id, cfg.intervalMs)
      return
    }

    busy.add(id)
    try {
      await sampleOnce(id)
      if (seq !== null) sampledAt.set(id, stamp)
    } finally {
      busy.delete(id)
    }
  }

  const sampleOnce = async (id) => {
    if (!running.has(id)) return
    const session = findSession(id)
    if (!session) {
      console.log(`[dsh-session-progress] ${id} is no longer live; dropping sampler`)
      return
    }
    const llm = typeof ctx.get === 'function' ? ctx.get('llm') : undefined
    if (!llm || typeof llm.stream !== 'function') {
      console.warn('[dsh-session-progress] llm service unavailable; skipping sample')
      schedule(id, cfg.intervalMs)
      return
    }

    if (!(await ensureRoute())) {
      // No readable catalog yet: this machine has no usable provider/model.
      // Wait for one instead of calling a route that cannot exist.
      if (!warnedNoCatalog) {
        warnedNoCatalog = true
        console.warn('[dsh-session-progress] no model catalog yet; waiting before sampling')
      }
      schedule(id, cfg.intervalMs)
      return
    }

    await probeEffort(llm)

    let transcript = null
    let digest = ''
    try {
      const built = buildContext(session, cfg.maxContextChars, turnStartedAt.get(id) ?? 0)
      transcript = built ? built.text : null
      digest = built ? built.stats : ''
    } catch (error) {
      console.warn('[dsh-session-progress] cannot read session messages:', error?.message ?? error)
    }

    const entry = state.get(id) ?? {
      id,
      p: cfg.seedP,
      o: cfg.opacity,
      note: '',
      samples: 0,
    }
    // `at` is what "most recent" means for the visible-band cap.
    entry.at = Date.now()
    state.set(id, entry)
    trimToLimit(id)
    broadcast()

    /** The number the last sample left behind; the model gets to move off it. */
    const before = Math.max(0, Math.min(95, Number(entry.p) || 0))
    /** The user spoke mid-turn: the rest of the turn may be a different job. */
    const revised = Boolean(entry.replan)

    const prompt = [
      `会话：${id}`,
      entry.samples === 0
        ? '当前进度：本轮还没有估过，这是第一次。'
        : `当前进度：${before}%（你上一次给的数字，当时阶段是「${entry.note || '未命名'}」）。本轮这是第 ${entry.samples + 1} 次估计。`,
      '请把下面这份记录和你上次给出的数字对照着看：这段时间里又推进了多少？有没有停滞、返工、或者你上次估高了？',
      '进度可以往上，也可以往下 —— 由你判断，宿主不会把你上次的数字当底线。',
      transcript ? `本轮记录：\n${transcript}` : '本轮记录：（还读不到消息）',
      digest ? `对照要点：${digest}。` : null,
      revised
        ? '注意：用户在你工作途中补充了新的要求（见本轮记录末尾）。之前那次进度估计依据的是旧目标，已经过时 —— 请只按最新要求重新评估剩余工作量，给一个更真实的数字，可以比上一次低。'
        : null,
      entry.resumed
        ? `注意：上一轮在中途被打断了（可能是你被停掉或 DSH 重启），当时已经做到 ${entry.p}%。现在这一轮是接着做的，色带会从那个数字继续，请不要因为"重新开始"就把它压回个位数。`
        : null,
      '请给出现在的进度。',
    ]
      .filter((line) => line !== null)
      .join('\n\n')

    const startedAt = Date.now()
    const controller = new AbortController()
    const killer = setTimeout(() => controller.abort(), cfg.timeoutMs)
    if (typeof killer?.unref === 'function') killer.unref()

    let text = ''
    let failure = ''
    /** The adapter reports token usage once per call, right before `finish`. */
    let usage = null
    try {
      const stream = llm.stream({
        provider: cfg.provider,
        model: cfg.model,
        reasoningEffort: effectiveEffort,
        system: SYSTEM_PROMPT,
        messages: [{ role: 'user', content: [{ type: 'text', text: prompt }] }],
        temperature: 0,
        // Reasoning tokens are charged to the same budget as the answer. At 120
        // the JSON was cut mid-string on roughly every other sample, which read
        // as "no JSON in output" (P-29).
        maxTokens: 600,
        signal: controller.signal,
      })
      for await (const chunk of stream) {
        if (!chunk || typeof chunk !== 'object') continue
        if (chunk.type === 'text-delta' && typeof chunk.text === 'string') text += chunk.text
        else if (chunk.type === 'usage') usage = normalizeUsage(chunk.usage)
        else if (chunk.type === 'finish') {
          const kind = chunk.reason?.kind
          if (kind === 'error' || kind === 'aborted') {
            failure = chunk.reason?.failure?.message ?? kind
          } else if (kind === 'max-tokens') {
            failure = '输出被 maxTokens 截断'
          }
        }
      }
    } catch (error) {
      failure = error?.message ?? String(error)
    } finally {
      clearTimeout(killer)
    }

    const ms = Date.now() - startedAt
    // A reply cut off by the token cap can still carry its number, so parse
    // first and let the failure text win only when nothing usable arrived.
    const parsed = parseProgress(text)
    const replyError = parsed ? '' : failure
    // Decide the next number here: the log row needs the stall verdict that
    // this very sample produces, so it has to exist before `record`.
    const proposed = parsed ? nextProgress(entry.p, parsed.p) : null
    // The verdict looks at the shape of the whole turn, not just this step:
    // a loop that re-estimates 45 → 72 → 45 keeps the number moving and would
    // never trip a "did it move" test on its own.
    if (parsed) {
      entry.window = Array.isArray(entry.window) ? entry.window : []
      entry.window.push({ p: proposed, note: parsed.note, at: Date.now() })
      while (entry.window.length > LOOP_WINDOW) entry.window.shift()
    }
    const tracked = parsed
      ? trackStall(entry.window, Date.now())
      : { stall: entry.stall || null, flat: entry.flat || 0, since: entry.flatSince || 0 }

    record({
      at: new Date().toISOString(),
      sessionId: id,
      turn: turns.get(id) ?? 0,
      // Without a title the log mixes every session into one anonymous list;
      // fall back to the caller-side short id when the session has none yet.
      sessionTitle: labelOf(session),
      model: `${cfg.provider}/${cfg.model}`,
      effort: effectiveEffort,
      ms,
      p: parsed ? parsed.p : null,
      // The number this sample moved away from, so the log can show a delta.
      prev: before,
      note: parsed ? parsed.note : '',
      raw: text.slice(0, 2000),
      tokens: usage,
      revised,
      stall: tracked.stall,
      // What the judge was told about the turn, so the panel can show the evidence.
      digest,
      error: replyError || (parsed ? '' : 'no JSON in output'),
    })

    if (running.has(id)) {
      if (parsed) {
        // The model owns the direction now: it saw `before` and the stage it
        // named last time, so a lower number is a real answer, not drift.
        entry.p = proposed
        entry.note = parsed.note
        entry.samples += 1
        entry.o = cfg.opacity
        entry.replan = false
        entry.flat = tracked.count
        entry.flatSince = tracked.since
        entry.stall = tracked.stall
        if (tracked.stall && tracked.stall.level !== entry.stallLogged) {
          entry.stallLogged = tracked.stall.level
          console.log(
            `[dsh-session-progress] ${id} looks ${tracked.stall.level} (${tracked.stall.reason}, ` +
              `${tracked.stall.count} signals, churn ${tracked.stall.churn})`,
          )
        }
        broadcast()
      }
      schedule(id, cfg.intervalMs)
    }
  }

  // ---- paint tick ---------------------------------------------------------
  // A turn that never ends (窗口崩过、会话被丢掉、宿主在回合中间重启) used to
  // leave its samples in "active" forever: the panel then grows a column that
  // shows a percentage from an hour ago and never moves, which reads as "the
  // log is broken". Anything still active for a session that is not running is
  // closed as interrupted on the next tick.
  const reapAbandonedTurns = () => {
    const stale = new Set()
    for (const entry of log) {
      if (entry.phase !== 'active') continue
      if (running.has(entry.sessionId)) continue
      stale.add(entry.sessionId)
    }
    for (const id of stale) {
      console.log(`[dsh-session-progress] ${id} ended without a turn/end; closing as interrupted`)
      closeTurn(id, 'interrupted')
    }
  }

  const tick = () => {
    reapAbandonedTurns()
    if (state.size > 0 || clients.size > 0) broadcast()
  }

  const timer = setInterval(tick, TICK_MS)
  if (typeof timer?.unref === 'function') timer.unref()

  ctx.effect(
    () => () => {
      clearInterval(timer)
      for (const handle of timers.values()) clearTimeout(handle)
      for (const handle of fades.values()) clearTimeout(handle)
      timers.clear()
      fades.clear()
      for (const res of clients) {
        try {
          res.end()
        } catch {
          /* the socket may already be gone */
        }
      }
      clients.clear()
      state.clear()
      running.clear()
      busy.clear()
      if (persistTimer) clearTimeout(persistTimer)
      persistTimer = null
      writeLogFile(log)
    },
    'dsh-session-progress: timers + streams',
  )

  // ---- HTTP face ----------------------------------------------------------
  const snapshotHandler = (req, res) => {
    if (!isLocalRequest(req)) return jsonResponse(res, 403, { error: 'local access only' })
    jsonResponse(res, 200, frame())
  }

  const debugHandler = (req, res) => {
    if (!isLocalRequest(req)) return jsonResponse(res, 403, { error: 'local access only' })
    let liveSessions = []
    try {
      liveSessions = (ctx.sessions?.list?.() ?? []).map((session) => ({
        id: String(session?.id ?? ''),
        seq: Number(session?.seq ?? 0),
      }))
    } catch (error) {
      liveSessions = [{ id: `error: ${String(error)}` }]
    }
    jsonResponse(res, 200, {
      config: cfg,
      effort: effectiveEffort,
      offeredEfforts,
      running: [...running],
      samplers: [...timers.keys()],
      painted: [...state.values()],
      clients: clients.size,
      clientTags: [...clientTags.keys()],
      samples: log.length,
      liveSessions,
      turns: [...turns.entries()],
      resumeP: [...resumeP.entries()],
      active: log.filter((entry) => entry.phase === 'active').length,
      // How many scheduled samples were skipped because the turn had produced
      // nothing new: this is the token bill that /idle skipping saves.
      skippedIdle,
      logHits,
    logHitAt: logHitAt ? new Date(logHitAt).toISOString() : null,
    logApply: [...logApply.values()],
      closed: log.filter((entry) => entry.phase === 'closed').length,
    })
  }

  // Which client build is actually talking to us. The browser half caches its
  // module, so "I restarted and nothing changed" has two very different causes;
  // this line tells them apart without asking anyone to open devtools.
  const clientTags = new Map()
  const noteClient = (req) => {
    try {
      const tag = new URL(req.url ?? '/', 'http://127.0.0.1').searchParams.get('client')
      if (tag) clientTags.set(tag, Date.now())
    } catch {
      // a malformed query must never break a sample
    }
  }

  const logHandler = async (req, res) => {
    noteClient(req)
    if (!isLocalRequest(req)) return jsonResponse(res, 403, { error: 'local access only' })
    const query = (() => {
      try {
        return new URL(req.url ?? '/', 'http://127.0.0.1').searchParams
      } catch {
        return new URLSearchParams()
      }
    })()
    const limit = (() => {
      const raw = Number(query.get('limit'))
      return Number.isFinite(raw) && raw > 0 ? Math.min(LOG_LIMIT, raw) : 80
    })()
    // A poll that follows the same version costs one line instead of the log.
    const since = Number(query.get('since'))
    logHits += 1
    logHitAt = Date.now()
    const tag = String(query.get('client') || '').slice(0, 40)
    const applied = Number(query.get('applied'))
    const beat = Number(query.get('beat'))
    if (tag) {
      logApply.set(tag, {
        tag,
        applied: Number.isFinite(applied) ? applied : null,
        beat: Number.isFinite(beat) ? beat : null,
        at: logHitAt,
      })
      noteClient(req)
    }

    if (query.get('since') !== null && Number.isFinite(since) && since === logVersion) {
      return jsonResponse(res, 200, { version: logVersion, unchanged: true, tokens: sumTokens(log) })
    }
    let catalogEmpty = false
    try {
      await ensureRoute()
      catalogEmpty = (await describeModels()).length === 0
    } catch {
      catalogEmpty = false
    }
    const active = log.filter((entry) => entry.phase === 'active')
    const closed = log.filter((entry) => entry.phase === 'closed')
    // History only needs what the column draws (who, which turn, when, how far,
    // what it said, how it ended). The model output in `raw` is 2 KB a row and
    // the column never shows it -- trimming that here is what makes it cheap
    // enough to load on the first paint instead of hiding behind a button.
    // `historyBefore` is an `at` cursor, so appending new closed rows at the
    // top of the list never shifts a page that is already in flight.
    const wantsHistory = query.get('history') !== '0'
    const historyPage = Math.max(1, Math.min(400, Number(query.get('historyLimit')) || HISTORY_PAGE))
    const before = query.get('historyBefore') || ''
    const newestFirst = closed.slice().reverse()
    const behind = before ? newestFirst.filter((entry) => String(entry.at) < before) : newestFirst
    const page = behind.slice(0, historyPage)
    jsonResponse(res, 200, {
      version: logVersion,
      config: cfg,
      effort: effectiveEffort,
      routeFallback,
      catalogEmpty,
      total: log.length,
      active: active.length,
      tokens: sumTokens(log),
      entries: active.slice(-limit).reverse(),
      history: wantsHistory ? page : [],
      historyMore: wantsHistory ? behind.length > page.length : closed.length > 0,
      historyCursor: page.length > 0 ? page[page.length - 1].at : null,
      historyTotal: closed.length,
      interruptedTotal: closed.filter((entry) => entry.outcome === 'interrupted').length,
    })
  }

  const eventsHandler = (req, res) => {
    if (!isLocalRequest(req)) return jsonResponse(res, 403, { error: 'local access only' })
    noteClient(req)
    res.writeHead(200, {
      'content-type': 'text/event-stream; charset=utf-8',
      'cache-control': 'no-store',
      connection: 'keep-alive',
    })
    res.write('retry: 2000\n\n')
    clients.add(res)
    push(res)
    req.on('close', () => clients.delete(res))
  }

  // ---- settings -----------------------------------------------------------
  const getLlm = () => (typeof ctx.get === 'function' ? ctx.get('llm') : undefined)

  /** Re-arm every running session so a new interval applies immediately. */
  const rescheduleAll = () => {
    for (const id of [...timers.keys()]) clearTimer(id)
    for (const id of running) {
      if (!cfg.enabled) break
      if (id === undefined || id === null) continue
      schedule(id, 500)
    }
  }

  /**
   * Apply a partial config from the settings UI: clamp, persist, re-probe the
   * model, re-arm the timers.
   */
  const applyConfig = (patch) => {
    const next = sanitizeConfig(patch, cfg)
    const modelChanged = next.provider !== cfg.provider || next.model !== cfg.model
    Object.assign(cfg, next)
    if (modelChanged) {
      // Re-check that the newly chosen route exists on this machine.
      routeResolved = false
      routeFallback = false
    }
    if (modelChanged || next.reasoningEffort !== effectiveEffort) {
      effortProbed = false
      effectiveEffort = cfg.reasoningEffort
      offeredEfforts = []
    }
    catalogAt = 0
    const persisted = writeConfigFile(cfg)
    rescheduleAll()
    broadcast()
    bumpLog()
    console.log(
      `[dsh-session-progress] config ${cfg.provider}/${cfg.model} effort=${cfg.reasoningEffort} every ${Math.round(cfg.intervalMs / 1000)}s${persisted ? '' : ' (not persisted)'}`,
    )
    return cfg
  }

  /** provider/model/effort catalog for the settings selects (cached 60s). */
  let catalog = null
  let catalogAt = 0
  const describeModels = async () => {
    if (catalog && Date.now() - catalogAt < 60000) return catalog
    const llm = getLlm()
    if (!llm || typeof llm.listModels !== 'function') return (catalog = [])
    const out = []
    let providers = []
    try {
      const list = typeof llm.listProviders === 'function' ? await llm.listProviders() : []
      providers = (Array.isArray(list) ? list : []).slice(0, 8)
    } catch {
      providers = []
    }
    if (providers.length === 0) providers = [cfg.provider]
    for (const provider of providers) {
      const providerId = idOf(provider, 'id', 'provider', 'name')
      if (!providerId) continue
      let models = []
      try {
        models = await llm.listModels(providerId)
      } catch {
        models = []
      }
      for (const model of (Array.isArray(models) ? models : []).slice(0, 40)) {
        const modelId = idOf(model, 'id', 'model', 'name')
        if (!modelId) continue
        let efforts = effortIds(model)
        let defaultEffort = typeof model?.reasoning?.defaultEffort === 'string' ? model.reasoning.defaultEffort : ''
        if (efforts.length === 0) {
          try {
            const info = await llm.resolveModelInfo?.(providerId, modelId)
            efforts = effortIds(info)
            defaultEffort = typeof info?.reasoning?.defaultEffort === 'string' ? info.reasoning.defaultEffort : defaultEffort
          } catch {
            efforts = []
          }
        }
        out.push({
          provider: providerId,
          model: modelId,
          label: `${providerId} / ${modelId}`,
          efforts,
          defaultEffort,
        })
      }
    }
    catalog = out
    catalogAt = Date.now()
    return catalog
  }

  /**
   * The shipped default route (deepseek-account/deepseek-flash) is only a
   * preference. Another machine may have a different account or vendor, and
   * forcing a route that does not exist would make the band silently never
   * appear, so adopt a real model the first time we can see the catalog.
   */
  const ensureRoute = async () => {
    if (routeResolved) return true
    const models = await describeModels()
    if (models.length === 0) return false
    routeResolved = true
    if (models.some((item) => item.provider === cfg.provider && item.model === cfg.model)) return true
    const pick = pickRoute(models)
    if (!pick) return false
    console.log(
      `[dsh-session-progress] ${cfg.provider}/${cfg.model} is not available on this machine; using ${pick.provider}/${pick.model}`,
    )
    cfg.provider = pick.provider
    cfg.model = pick.model
    routeFallback = true
    effortProbed = false
    effectiveEffort = cfg.reasoningEffort
    return true
  }

  const configPayload = async () => {
    // Show the real effective route and effort on the settings page even
    // before the first sample of this process.
    await ensureRoute()
    if (!effortProbed) await probeEffort(getLlm())
    const models = await describeModels()
    return {
      config: { ...cfg },
      effectiveRoute: { provider: cfg.provider, model: cfg.model },
      effectiveEffort,
      offeredEfforts,
      models,
      routeFallback,
      catalogEmpty: models.length === 0,
      stateFile: STATE_FILE,
    }
  }

  /**
   * WorkBuddy lives in another plugin, so it is reached through the optional
   * `workbuddy` service. `ctx.get` is used instead of `inject` on purpose: this
   * plugin must keep painting the band on machines that never install WB.
   */
  let wbCache = { at: 0, payload: null }
  const wbFace = () => {
    try {
      return typeof ctx.get === 'function' ? ctx.get('workbuddy') : undefined
    } catch {
      return undefined
    }
  }
  /**
   * One page of WB runs.
   *
   * `before` is the `startedAt` of the oldest row the panel already has, so the
   * next page is simply "everything older than that". WB has no percentage, so
   * "progress" here means: how many rounds so far, and how long it has been
   * running — the running record gets `elapsedMs` on every poll for that.
   */
  async function wbSnapshot(query) {
    const now = Date.now()
    const wanted = Math.max(1, Math.min(80, Number(query && query.get('limit')) || WB_HISTORY))
    const before = String((query && query.get('before')) || '')
    const cacheKey = wanted + '|' + before
    if (wbCache.payload && wbCache.key === cacheKey && now - wbCache.at < WB_CACHE_MS) {
      return wbCache.payload
    }
    const wb = wbFace()
    let payload
    if (!wb || typeof wb.list !== 'function') {
      payload = wbUnavailable('没有可用的 workbuddy 服务（dsh-workbuddy-panel 未安装，或装完还没重启 DSH）')
    } else {
      try {
        const running = wb.list({ state: 'running' })
        // Ask for a wide slice once, then page it here: WB sorts by mtime and a
        // cursor it owns would drift the moment a new run lands on top.
        const all = wb.list({ state: 'history', limit: 400 })
        const rows = Array.isArray(all && all.runs) ? all.runs : []
        const behind = before ? rows.filter((run) => String(run.startedAt || '') < before) : rows
        const page = behind.slice(0, wanted)
        payload = wbPayload(running && running.runs, page, {
          historyTotal: Number((all && all.total) || rows.length) || rows.length,
          historyMore: behind.length > page.length,
          historyCursor: page.length ? String(page[page.length - 1].startedAt || '') : '',
        })
        payload.logDir = String((running && running.dir) || (all && all.dir) || '')
        payload.scanned = Number((running && running.total) || (all && all.total) || 0)
      } catch (error) {
        payload = wbUnavailable(String((error && error.message) || error))
      }
    }
    wbCache = { at: now, key: cacheKey, payload }
    return payload
  }
  const wbHandler = async (req, res) => {
    if (!isLocalRequest(req)) {
      jsonResponse(res, 403, { error: 'local access only' })
      return
    }
    const url = new URL(String(req.url || ''), 'http://127.0.0.1')
    jsonResponse(res, 200, await wbSnapshot(url.searchParams))
  }

  const configHandler = async (req, res) => {
    if (!isLocalRequest(req)) {
      jsonResponse(res, 403, { error: 'local access only' })
      return
    }
    try {
      if (req.method === 'POST') {
        const body = await readJsonBody(req)
        // `reset: true` means "back to the shipped defaults" — the defaults live
        // here, not in the browser, so there is only one copy of them.
        if (body && body.reset === true) {
          applyConfig(DEFAULT_CONFIG)
          console.log('[dsh-session-progress] settings restored to defaults')
        } else {
          applyConfig(body)
        }
      }
      jsonResponse(res, 200, await configPayload())
    } catch (error) {
      jsonResponse(res, 400, { error: String(error?.message ?? error) })
    }
  }

  if (typeof ctx.inject === 'function') {
    ctx.inject(['webServer'], (httpCtx) => {
      httpCtx.effect(
        () => httpCtx.webServer.register({ kind: 'exact', path: SNAPSHOT_PATH, handler: snapshotHandler }),
        'dsh-session-progress: snapshot endpoint',
      )
      httpCtx.effect(
        () => httpCtx.webServer.register({ kind: 'exact', path: EVENTS_PATH, handler: eventsHandler }),
        'dsh-session-progress: event stream',
      )
      httpCtx.effect(
        () => httpCtx.webServer.register({ kind: 'exact', path: DEBUG_PATH, handler: debugHandler }),
        'dsh-session-progress: debug endpoint',
      )
      httpCtx.effect(
        () => httpCtx.webServer.register({ kind: 'exact', path: LOG_PATH, handler: logHandler }),
        'dsh-session-progress: sample log endpoint',
      )
      httpCtx.effect(
        () => httpCtx.webServer.register({ kind: 'exact', path: CONFIG_PATH, handler: configHandler }),
        'dsh-session-progress: config endpoint',
      )
      httpCtx.effect(
        () => httpCtx.webServer.register({ kind: 'exact', path: WB_PATH, handler: wbHandler }),
        'dsh-session-progress: workbuddy runs',
      )
    })
  }
}

// Exported for the tests: the log label must never be a bare id when a
// session already has a title or an opening request.
export { labelOf, titleOf, buildContext, describeTurn, parseProgress }
