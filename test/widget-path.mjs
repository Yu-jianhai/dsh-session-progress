// The desktop widget lives in several possible places; the plugin must pick the
// first one that exists and never throw when none do. This pins the order that
// matters in the field: a user-placed copy in ~/.dsh/widgets wins over the copy
// shipped inside the npm package, so someone can drop in a local build without
// editing code.
import os from 'node:os'
import path from 'node:path'
import fs from 'node:fs'
import assert from 'node:assert/strict'
import { fileURLToPath } from 'node:url'

// Never spawn the widget from a test run.
process.env.DSP_NO_WIDGET = '1'

const { resolveWidgetExe, widgetCandidates } = await import('../lib/index.js')

const pkgRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const pkgCopy = path.join(pkgRoot, 'widget', 'DSHProgressWidget.exe')
const userCopy = path.join(os.homedir(), '.dsh', 'widgets', 'DSHProgressWidget.exe')

// --- the shipped copy is part of the package ---
assert.equal(fs.existsSync(pkgCopy), true, 'widget/DSHProgressWidget.exe ships with the package')

// --- order ---
const names = widgetCandidates({
  widgetPath: 'C:/custom/widget.exe',
}).map((item) => path.resolve(item).toLowerCase())

assert.equal(names[0], path.resolve('C:/custom/widget.exe').toLowerCase(), 'widgetPath wins')
assert.equal(names.includes(pkgCopy.toLowerCase()), true, 'package copy is a candidate')
assert.equal(names.includes(userCopy.toLowerCase()), true, 'user copy is a candidate')
assert.ok(
  names.indexOf(userCopy.toLowerCase()) < names.indexOf(pkgCopy.toLowerCase()),
  'a user copy in ~/.dsh/widgets outranks the packaged copy',
)
assert.ok(
  names.indexOf(pkgCopy.toLowerCase()) <
    names.indexOf(path.resolve(pkgRoot, '..', 'ds-progress-widget', 'app', 'DSHProgressWidget.exe').toLowerCase()),
  'package copy outranks the development directory',
)

// empty / non-string entries are dropped instead of crashing the scan
const sparse = widgetCandidates({ widgetPath: '   ' })
assert.equal(sparse.some((item) => !item.trim()), false, 'blank entries are filtered out')

// --- resolution ---
if (process.platform === 'win32') {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'dsp-widget-'))
  const real = path.join(dir, 'DSHProgressWidget.exe')
  fs.writeFileSync(real, 'not a real exe')
  try {
    const missing = path.join(dir, 'nope.exe')
    assert.equal(
      resolveWidgetExe({}, [missing, real]),
      real,
      'the first candidate that exists wins',
    )
    assert.equal(resolveWidgetExe({}, [missing]), '', 'no candidate on disk resolves to empty')
    const dirOnly = path.join(dir, 'just-a-dir')
    fs.mkdirSync(dirOnly)
    assert.equal(
      resolveWidgetExe({}, [dirOnly, real]),
      real,
      'a directory with the right name is skipped',
    )
  } finally {
    fs.rmSync(dir, { recursive: true, force: true })
  }
}

console.log('\nwidget path assertions passed')
