import { describe, expect, it } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

const tokens = readFileSync(resolve(import.meta.dirname, '../src/tokens.css'), 'utf8')

function block(selector: string): string {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
  const match = new RegExp(`${escaped}\\s*\\{([^}]*)\\}`).exec(tokens)
  if (!match) throw new Error(`Missing token block: ${selector}`)
  return match[1] ?? ''
}

function token(source: string, name: string): string {
  const escaped = name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
  const match = new RegExp(`--${escaped}\\s*:\\s*([^;]+);`).exec(source)
  if (!match) throw new Error(`Missing --${name}`)
  return match[1]?.trim() ?? ''
}

function hex(value: string): [number, number, number] {
  const match = /^#([0-9a-f]{6})$/i.exec(value)
  if (!match) throw new Error(`Expected a six-digit hex token, got ${value}`)
  const digits = match[1] ?? ''
  return [0, 2, 4].map((offset) => Number.parseInt(digits.slice(offset, offset + 2), 16)) as [number, number, number]
}

function luminance(value: string): number {
  const channels = hex(value).map((channel) => {
    const normalized = channel / 255
    return normalized <= 0.04045 ? normalized / 12.92 : ((normalized + 0.055) / 1.055) ** 2.4
  })
  return 0.2126 * (channels[0] ?? 0) + 0.7152 * (channels[1] ?? 0) + 0.0722 * (channels[2] ?? 0)
}

function contrast(a: string, b: string): number {
  const first = luminance(a)
  const second = luminance(b)
  return (Math.max(first, second) + 0.05) / (Math.min(first, second) + 0.05)
}

function gradientStops(value: string): string[] {
  return [...value.matchAll(/#[0-9a-f]{6}/gi)].map((match) => match[0])
}

describe('design tokens', () => {
  const light = block(':root')
  const dark = block(":root[data-theme='dark']")

  it.each([
    ['light', light],
    ['dark', dark],
  ])('%s text and controls meet their contrast floors', (_theme, source) => {
    const surfaces = ['surface-1', 'surface-2', 'surface-3', 'surface-4'].map((name) => token(source, name))
    const text = token(source, 'text')
    expect(Math.min(...surfaces.map((surface) => contrast(text, surface)))).toBeGreaterThanOrEqual(12)
    expect(Math.min(...surfaces.map((surface) => contrast(token(source, 'text-2'), surface)))).toBeGreaterThanOrEqual(6)
    expect(Math.min(...surfaces.slice(0, 3).map((surface) => contrast(token(source, 'text-3'), surface)))).toBeGreaterThanOrEqual(4.5)
    const text4 = token(source, 'text-4')
    expect(Math.min(...surfaces.slice(0, 3).map((surface) => contrast(text4, surface)))).toBeGreaterThanOrEqual(4.5)
    expect(contrast(text4, surfaces[3] ?? '')).toBeGreaterThanOrEqual(4.5)
    expect(contrast(token(source, 'line-strong'), token(source, 'bg'))).toBeGreaterThanOrEqual(3)
    expect(contrast(token(source, 'line-strong'), token(source, 'surface-1'))).toBeGreaterThanOrEqual(3)
  })

  it('keeps text-3 out of surface-4 and text-4 assigned to it', () => {
    expect(tokens).not.toMatch(/--text-3\s*:[^;]*\/\*[^*]*surface-4/i)
    expect(tokens).toMatch(/--text-4\s*:/)
  })

  it.each([
    ['light', light],
    ['dark', dark],
  ])('%s semantic labels remain readable on their fixed backgrounds', (_theme, source) => {
    for (const state of ['info', 'ok', 'warn', 'error']) {
      expect(contrast(token(source, `${state}-text`), token(source, `${state}-bg`))).toBeGreaterThanOrEqual(4.5)
    }
  })

  it.each([
    ['light', light],
    ['dark', dark],
  ])('%s accent labels and gradient endpoints remain readable', (_theme, source) => {
    const ink = token(source, 'accent-gradient-ink')
    expect(contrast(token(source, 'accent'), token(source, 'on-accent'))).toBeGreaterThanOrEqual(4.5)
    for (const stop of gradientStops(token(source, 'accent-gradient'))) {
      expect(contrast(ink, stop)).toBeGreaterThanOrEqual(4.5)
    }
  })

  it('keeps utility colors distinct from semantic tones', () => {
    for (const source of [light, dark]) {
      for (const family of ['shell', 'read', 'write', 'search', 'web', 'record', 'schedule', 'agent', 'control']) {
        const familyColor = token(source, `tool-${family}`).toLowerCase()
        for (const state of ['warn', 'ok', 'error']) {
          expect(familyColor).not.toBe(token(source, `${state}-text`).toLowerCase())
        }
      }
    }
  })
})
