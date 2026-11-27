/**
 * dsh-solidworks - drive SolidWorks from a plan, not from screenshots.
 *
 * Registers two skills (the operational knowledge) and three tools that keep the
 * expensive, failure-prone parts out of the model loop:
 *
 *   solidworks_status  read-only, <1s, tells the model what the window title says
 *   solidworks_ready   status -> launch (WMI) -> new part (WM_COMMAND + MSAA)
 *   solidworks_build   replay a small mm-based modelling plan through typed COM
 *
 * The tools are intentionally sparse: the cheapest thing a model can do with a
 * desktop app is call one deterministic tool and read one JSON line. Every
 * screenshot or retry loop costs more than this entire plugin.
 */

import { spawn } from 'node:child_process'
import { copyFile, mkdir, readFile, stat, writeFile } from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const PROVIDER_NAME = 'dsh-solidworks-plan'
const BUNDLED_SKILL_RANK = 600

const SKILL_DESCRIPTION =
  'Start SolidWorks on this Windows machine and open a part document with deterministic, text-reported steps. ' +
  'Load it before any SolidWorks desktop automation instead of taking screenshots or retrying COM.'

const MODELING_DESCRIPTION =
  'Turn a 2D drawing into a simple SolidWorks part (extrude, cut, revolve, reference plane) by writing one ' +
  'millimetre-based modelling plan and replaying it with the solidworks_build tool. Use for brackets, plates and ' +
  'similar simple parts; it is far cheaper than driving the SolidWorks UI step by step.'

const MODELING_NAME = 'solidworks-modeling'

const SKILL_BODY_URL = new URL('./assets/skills/solidworks-startup.md', import.meta.url)
const MODELING_BODY_URL = new URL('./assets/skills/solidworks-modeling.md', import.meta.url)
const RESOURCE_BASE = {
  kind: 'directory',
  path: fileURLToPath(new URL('./assets/', import.meta.url)),
}
const INVOCATION = Object.freeze({ modelInvocable: true, userInvocable: true })

const SCRIPT_DIR = fileURLToPath(new URL('./assets/scripts/', import.meta.url))
const CAD_DIR = fileURLToPath(new URL('./assets/cad/', import.meta.url))
const POWERSHELL = 'C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe'
const CSC = 'C:\\Windows\\Microsoft.NET\\Framework64\\v4.0.30319\\csc.exe'

/* SolidWorks install: override with SOLIDWORKS_EXE when SolidWorks lives elsewhere. */
const SW_EXE = process.env.SOLIDWORKS_EXE && process.env.SOLIDWORKS_EXE.trim() !== ''
  ? process.env.SOLIDWORKS_EXE.trim()
  : 'E:\\sw2025\\SOLIDWORKS\\SLDWORKS.exe'
const SW_INTEROP_DIR = path.dirname(SW_EXE)

const STARTUP_CANDIDATE = Object.freeze({
  name: 'solidworks-startup',
  description: SKILL_DESCRIPTION,
  invocation: INVOCATION,
  provider: PROVIDER_NAME,
  source: 'bundled',
  rank: BUNDLED_SKILL_RANK,
  resourceBase: RESOURCE_BASE,
  locator: SKILL_BODY_URL,
})

const MODELING_CANDIDATE = Object.freeze({
  name: MODELING_NAME,
  description: MODELING_DESCRIPTION,
  invocation: INVOCATION,
  provider: PROVIDER_NAME,
  source: 'bundled',
  rank: BUNDLED_SKILL_RANK,
  resourceBase: RESOURCE_BASE,
  locator: MODELING_BODY_URL,
})

const SKILLS = [
  { candidate: STARTUP_CANDIDATE, bodyUrl: SKILL_BODY_URL },
  { candidate: MODELING_CANDIDATE, bodyUrl: MODELING_BODY_URL },
]

const provider = {
  name: PROVIDER_NAME,

  list() {
    return Promise.resolve(SKILLS.map(skill => skill.candidate))
  },

  async get(locatorOrName) {
    const key = typeof locatorOrName === 'string' ? locatorOrName : ''
    const found = SKILLS.find(skill => skill.candidate.name === key)
      || SKILLS.find(skill => String(skill.candidate.locator) === key)
      || SKILLS[0]
    return {
      name: found.candidate.name,
      description: found.candidate.description,
      invocation: INVOCATION,
      provider: PROVIDER_NAME,
      source: 'bundled',
      resourceBase: RESOURCE_BASE,
      content: await readFile(found.bodyUrl, 'utf8'),
    }
  },
}

/* ------------------------------------------------------------------ scripts */

const LAST_JSON_LINE = /^\s*\{[\s\S]*\}\s*$/

function errorResult(detail, extra = {}) {
  return { state: 'error', process: false, title: '', pid: 0, detail, ...extra }
}

function parseScriptOutput(stdout, stderr) {
  const lines = String(stdout).split(/\r?\n/).filter(line => line.trim() !== '')
  for (let index = lines.length - 1; index >= 0; index -= 1) {
    const line = lines[index].trim()
    if (!LAST_JSON_LINE.test(line)) continue
    try {
      const value = JSON.parse(line)
      if (value && typeof value === 'object' && !Array.isArray(value)) return value
    } catch {
      /* keep scanning upwards */
    }
  }
  const tail = String(stderr || stdout).trim().split(/\r?\n/).slice(-4).join(' | ')
  return errorResult(tail === '' ? 'the script returned no JSON' : `the script returned no JSON: ${tail}`)
}

function lastJsonObject(stdout, stderr) {
  const lines = String(stdout).split(/\r?\n/).filter(line => line.trim() !== '')
  for (let index = lines.length - 1; index >= 0; index -= 1) {
    const line = lines[index].trim()
    if (!LAST_JSON_LINE.test(line)) continue
    try {
      const value = JSON.parse(line)
      if (value && typeof value === 'object' && !Array.isArray(value)) return value
    } catch {
      /* keep scanning upwards */
    }
  }
  const tail = String(stderr || stdout).trim().split(/\r?\n/).slice(-4).join(' | ')
  return { ok: false, error: tail === '' ? 'the builder returned no JSON' : `the builder returned no JSON: ${tail}` }
}

/**
 * Run one of the bundled PowerShell scripts and resolve with its last JSON line.
 * Never rejects: a spawn failure, a timeout, or cancellation becomes a JSON
 * error value the model can read, because a tool that throws teaches nothing.
 */
function runScript(script, args = [], { signal, timeoutMs = 300000 } = {}) {
  return new Promise((resolve) => {
    let settled = false
    let timer

    const child = spawn(
      POWERSHELL,
      [
        '-NoProfile',
        '-NonInteractive',
        '-ExecutionPolicy',
        'Bypass',
        '-File',
        path.join(SCRIPT_DIR, script),
        ...args,
      ],
      { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] },
    )

    let stdout = ''
    let stderr = ''

    const settle = (value) => {
      if (settled) return
      settled = true
      clearTimeout(timer)
      if (signal && onAbort) signal.removeEventListener('abort', onAbort)
      resolve(value)
    }

    const stop = () => {
      try {
        child.kill()
      } catch {
        /* already gone */
      }
    }

    const onAbort = () => {
      stop()
      settle(errorResult(`cancelled while running ${script}`))
    }

    if (signal) {
      if (signal.aborted) {
        stop()
        settle(errorResult(`cancelled before running ${script}`))
        return
      }
      signal.addEventListener('abort', onAbort, { once: true })
    }

    timer = setTimeout(() => {
      stop()
      settle(errorResult(`${script} did not finish within ${Math.round(timeoutMs / 1000)}s`))
    }, timeoutMs)

    child.stdout.on('data', (chunk) => { stdout += chunk })
    child.stderr.on('data', (chunk) => { stderr += chunk })
    child.on('error', (error) => settle(errorResult(`could not start PowerShell: ${error.message}`)))
    child.once('close', () => settle(parseScriptOutput(stdout, stderr)))
  })
}

/* ------------------------------------------------------------------- driver */

const DRIVER_DIR = path.join(os.tmpdir(), 'dsh-solidworks-driver')
const DRIVER_EXE = path.join(DRIVER_DIR, 'swbuild.exe')
const DRIVER_SRC = path.join(CAD_DIR, 'swbuild.cs')
let driverReady = null

async function fileNewerThan(target, source) {
  try {
    const [a, b] = await Promise.all([stat(target), stat(source)])
    return a.mtimeMs >= b.mtimeMs
  } catch {
    return false
  }
}

function run(command, args, { timeoutMs = 120000 } = {}) {
  return new Promise((resolve) => {
    const child = spawn(command, args, { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] })
    let stdout = ''
    let stderr = ''
    const timer = setTimeout(() => {
      try { child.kill() } catch { /* gone */ }
    }, timeoutMs)
    child.stdout.on('data', (chunk) => { stdout += chunk })
    child.stderr.on('data', (chunk) => { stderr += chunk })
    child.on('error', (error) => {
      clearTimeout(timer)
      resolve({ code: -1, stdout, stderr: `${stderr}${error.message}` })
    })
    child.once('close', (code) => {
      clearTimeout(timer)
      resolve({ code, stdout, stderr })
    })
  })
}

/**
 * Compile the COM driver once per process (and again when the .cs source or the
 * SolidWorks interop assemblies change). The interop DLLs must sit next to the
 * executable, otherwise the driver dies before printing anything.
 */
function ensureDriver() {
  if (driverReady) return driverReady
  driverReady = (async () => {
    const interopSldworks = path.join(SW_INTEROP_DIR, 'SolidWorks.Interop.sldworks.dll')
    const interopSwconst = path.join(SW_INTEROP_DIR, 'SolidWorks.Interop.swconst.dll')
    try {
      await stat(interopSldworks)
      await stat(interopSwconst)
    } catch {
      return { ok: false, error: `SolidWorks interop assemblies not found in ${SW_INTEROP_DIR}` }
    }
    try {
      await mkdir(DRIVER_DIR, { recursive: true })
      if (await fileNewerThan(DRIVER_EXE, DRIVER_SRC) && await fileNewerThan(DRIVER_EXE, interopSldworks)) {
        return { ok: true, error: '' }
      }
      await copyFile(interopSldworks, path.join(DRIVER_DIR, 'SolidWorks.Interop.sldworks.dll'))
      await copyFile(interopSwconst, path.join(DRIVER_DIR, 'SolidWorks.Interop.swconst.dll'))
      const compiled = await run(CSC, [
        '/nologo',
        '/codepage:65001',
        `/out:${DRIVER_EXE}`,
        `/r:${path.join(DRIVER_DIR, 'SolidWorks.Interop.sldworks.dll')}`,
        `/r:${path.join(DRIVER_DIR, 'SolidWorks.Interop.swconst.dll')}`,
        DRIVER_SRC,
      ], { timeoutMs: 120000 })
      if (compiled.code !== 0) {
        return { ok: false, error: `driver compile failed: ${compiled.stderr.trim().split(/\r?\n/).slice(-2).join(' | ')}` }
      }
      return { ok: true, error: '' }
    } catch (error) {
      return { ok: false, error: `driver setup failed: ${error.message}` }
    }
  })()
  return driverReady
}

async function runPlan(plan, { signal, timeoutMs = 300000 } = {}) {
  const driver = await ensureDriver()
  if (!driver.ok) return { ok: false, error: driver.error }
  const planPath = path.join(DRIVER_DIR, 'plan.txt')
  await writeFile(planPath, String(plan).replace(/\r\n/g, '\n'), 'utf8')
  return new Promise((resolve) => {
    let settled = false
    let stdout = ''
    let stderr = ''
    const child = spawn(DRIVER_EXE, [planPath], { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] })
    const settle = (value) => {
      if (settled) return
      settled = true
      clearTimeout(timer)
      if (signal && onAbort) signal.removeEventListener('abort', onAbort)
      resolve(value)
    }
    const stop = () => { try { child.kill() } catch { /* gone */ } }
    const onAbort = () => { stop(); settle({ ok: false, error: 'cancelled' }) }
    if (signal) {
      if (signal.aborted) { stop(); settle({ ok: false, error: 'cancelled before the plan started' }); return }
      signal.addEventListener('abort', onAbort, { once: true })
    }
    const timer = setTimeout(() => {
      stop()
      settle({ ok: false, error: `the builder did not finish within ${Math.round(timeoutMs / 1000)}s` })
    }, timeoutMs)
    child.stdout.on('data', (chunk) => { stdout += chunk })
    child.stderr.on('data', (chunk) => { stderr += chunk })
    child.on('error', (error) => settle({ ok: false, error: `could not start the builder: ${error.message}` }))
    child.once('close', () => settle(lastJsonObject(stdout, stderr)))
  })
}

async function ensureSolidWorks(signal) {
  const status = await runScript('sw-status.ps1', [], { signal, timeoutMs: 60000 })
  if (status.state === 'error') return status
  if (status.process) return status
  return runScript('sw-start.ps1', ['-ExePath', SW_EXE], { signal, timeoutMs: 240000 })
}

/* -------------------------------------------------------------------- tools */

const SNAPSHOT_SCHEMA = {
  type: 'object',
  properties: {
    state: {
      type: 'string',
      description: 'not-started | starting | shell-only | document-open | template-dialog | blocked-dialog | error',
    },
    process: { type: 'boolean', description: 'Whether a SLDWORKS.exe process exists.' },
    title: { type: 'string', description: 'Main window title, the single source of truth for state.' },
    pid: { type: 'integer', description: 'SolidWorks process id (0 when not running).' },
    dialog: { type: 'string', description: 'dialog kind: none | template-dialog | other-dialog' },
    detail: { type: 'string', description: 'One English sentence describing the state in plain terms.' },
    action: { type: 'string', description: 'What this call did: already-running | launched | already-open | created.' },
    template: { type: 'string', description: 'Template applied to the new document.' },
    mechanism: { type: 'string', description: 'How the new document was requested, for diagnostics only.' },
    dismissedPrompts: { type: 'string', description: 'Startup prompts answered automatically (answered with No/Disable).' },
    elapsedSeconds: { type: 'number', description: 'Wall-clock cost of this call.' },
    phases: { type: 'string', description: 'Per-phase timings when available.' },
  },
  required: ['state'],
}

const BUILD_SCHEMA = {
  type: 'object',
  properties: {
    ok: { type: 'boolean', description: 'True when every plan command succeeded.' },
    error: { type: 'string', description: 'Failure code such as refplane-angle-not-applied, empty when ok.' },
    document: { type: 'string', description: 'Document name the plan ran on.' },
    features: { type: 'integer', description: 'Feature count after the plan.' },
    checks: {
      type: 'array',
      description: 'Verification lines: bbox-mm, face radii, reference plane normals.',
      items: { type: 'string' },
    },
    elapsedSeconds: { type: 'number', description: 'Wall-clock cost of this call.' },
  },
  required: ['ok'],
}

function renderValue(_args, value) {
  return [{ type: 'text', text: JSON.stringify(value) }]
}

const STATUS_TOOL = {
  name: 'solidworks_status',
  description:
    'Report the SolidWorks state on this Windows machine as one JSON line: not-started, starting, shell-only, ' +
    'document-open, template-dialog or blocked-dialog, read from the window title. Read-only and fast (under a ' +
    'second). Call this instead of taking screenshots or guessing whether SolidWorks is up.',
  parameters: {
    type: 'object',
    properties: {},
    additionalProperties: false,
  },
  output: { schema: SNAPSHOT_SCHEMA, render: renderValue },
  timeoutMs: 60000,
  async execute(_args, exec) {
    return runScript('sw-status.ps1', [], { signal: exec && exec.signal, timeoutMs: 60000 })
  },
}

const READY_TOOL = {
  name: 'solidworks_ready',
  description:
    'Make SolidWorks ready with a new part document open: start SolidWorks if needed (out-of-process, survives the ' +
    'tool call), answer blocking startup prompts, open the New Document dialog and apply the template, then verify ' +
    'the title. Returns the final JSON snapshot; on failure it reports once with a detail string and must not be ' +
    'retried in a loop.',
  parameters: {
    type: 'object',
    properties: {
      template: {
        type: 'string',
        description: "Template name to apply, matched by name in the New Document dialog. Default 'gb_part'.",
      },
    },
    additionalProperties: false,
  },
  output: { schema: SNAPSHOT_SCHEMA, render: renderValue },
  timeoutMs: 480000,
  async execute(args, exec) {
    const signal = exec && exec.signal
    const requested = args && typeof args.template === 'string' ? args.template.trim() : ''
    const template = requested === '' ? 'gb_part' : requested
    const startedAt = Date.now()

    const status = await runScript('sw-status.ps1', [], { signal })

    if (status.state === 'error') return status
    if (status.state === 'document-open') {
      return { ...status, action: 'already-open', elapsedSeconds: round(status.elapsedSeconds || secondsSince(startedAt)) }
    }

    let snapshot = status
    if (!status.process) {
      snapshot = await runScript('sw-start.ps1', ['-ExePath', SW_EXE], { signal, timeoutMs: 240000 })
      // Only report these back: anything else means SLDWORKS.exe exists now, so the
      // New Document step has a window to talk to.
      if (snapshot.state === 'error' || snapshot.state === 'not-started' || snapshot.state === 'crashed') {
        return snapshot
      }
      if (snapshot.process === false) return snapshot
    }

    const created = await runScript('sw-new-part.ps1', ['-TemplateName', template], { signal, timeoutMs: 180000 })
    const phases = [snapshot.phases, created.phases].filter(Boolean).join(';')
    return {
      ...created,
      action: created.state === 'document-open' ? 'created' : 'failed',
      template: created.template || template,
      ...(phases === '' ? {} : { phases }),
      elapsedSeconds: round(secondsSince(startedAt)),
    }
  },
}

const BUILD_TOOL = {
  name: 'solidworks_build',
  description:
    'Replay a SolidWorks modelling plan through the typed COM API and return one compact JSON line. The plan is ' +
    'plain text, one command per line, all lengths in millimetres; it starts SolidWorks and a new part by itself. ' +
    'Use it to build a whole simple part in one call (sketch, extrude, cut, reference plane) instead of driving the ' +
    'UI or writing COM scripts. On failure read the error code, fix the plan, and call once more; never retry blindly.',
  parameters: {
    type: 'object',
    properties: {
      plan: {
        type: 'string',
        description:
          'Plan commands separated by newlines. Example: "new\\nplane top\\nsketch\\nrect -20 -10 20 10\\nclose\\n' +
          'extrude 10\\nverify". Commands: new, plane front|top|right|<name>, face x y z dx dy dz, top, sketch, ' +
          'line x1 y1 z1 x2 y2 z2, arc3 x1 y1 z1 x2 y2 z2 x3 y3 z3, circle x y z r, circle-w x y z r, rect x1 y1 ' +
          'x2 y2, edge, close, extrude depth [flip], cut through|both|depth d, refplane angleDeg [base], delete ' +
          'name, verify, dump, focus.',
      },
    },
    required: ['plan'],
    additionalProperties: false,
  },
  output: { schema: BUILD_SCHEMA, render: renderValue },
  timeoutMs: 480000,
  async execute(args, exec) {
    const signal = exec && exec.signal
    const startedAt = Date.now()
    const plan = args && typeof args.plan === 'string' ? args.plan : ''
    if (plan.trim() === '') return { ok: false, error: 'empty plan', elapsedSeconds: 0 }

    const before = await ensureSolidWorks(signal)
    if (before.state === 'error') return { ok: false, error: before.detail, elapsedSeconds: round(secondsSince(startedAt)) }
    if (!before.process) {
      return { ok: false, error: 'SolidWorks did not start', elapsedSeconds: round(secondsSince(startedAt)) }
    }

    const result = await runPlan(plan, { signal })
    return { ...result, elapsedSeconds: result.elapsedSeconds || round(secondsSince(startedAt)) }
  },
}

function secondsSince(startedAt) {
  return (Date.now() - startedAt) / 1000
}

function round(value) {
  return Math.round(value * 10) / 10
}

/* ------------------------------------------------------------------- plugin */

export const name = PROVIDER_NAME
export const inject = ['skills', 'tools']

export function apply(ctx) {
  ctx.skills.registerProvider(() => provider)
  ctx.tools.register(STATUS_TOOL)
  ctx.tools.register(READY_TOOL)
  ctx.tools.register(BUILD_TOOL)
}
