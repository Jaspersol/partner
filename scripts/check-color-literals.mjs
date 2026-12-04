/** Reject colour literals outside the central token sheet and the pet document. */
import { readdirSync, readFileSync, statSync } from 'node:fs'
import { extname, join, relative } from 'node:path'

const ROOT = join(import.meta.dirname, '..')
const SOURCE = join(ROOT, 'ui', 'src')
const FILES = [...walk(SOURCE), join(ROOT, 'ui', 'pet.html')]
const ALLOWED = new Set([join(SOURCE, 'tokens.css')])
const COLOR = /(?:rgba?\(\s*[-+\d.]|hsla?\(\s*[-+\d.]|#[\da-f]{3,8}\b)/gi

function walk(directory) {
  const files = []
  for (const entry of readdirSync(directory)) {
    const path = join(directory, entry)
    if (statSync(path).isDirectory()) files.push(...walk(path))
    else if (['.vue', '.ts', '.css', '.html'].includes(extname(path))) files.push(path)
  }
  return files
}

const violations = []
for (const file of FILES) {
  if (ALLOWED.has(file)) continue
  const source = readFileSync(file, 'utf8').replace(/\/\*[\s\S]*?\*\//g, '').replace(/<!--[\s\S]*?-->/g, '')
  for (const match of source.matchAll(COLOR)) {
    const line = source.slice(0, match.index).split('\n').length
    violations.push(`${relative(ROOT, file)}:${line}: ${match[0]}`)
  }
}

if (violations.length > 0) {
  console.error(`Colour literals belong in ui/src/tokens.css:\n${violations.join('\n')}`)
  process.exit(1)
}

console.log(`Colour literals OK (${FILES.length} source files checked)`)
