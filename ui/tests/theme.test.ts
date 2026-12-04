import { beforeEach, describe, expect, it } from 'vitest'
import { applyGlass, readGlass } from '../src/theme'

describe('glass preference', () => {
  beforeEach(() => {
    window.localStorage.clear()
    document.documentElement.removeAttribute('data-glass')
  })

  it('defaults to opaque layers when no preference exists', () => {
    expect(readGlass()).toBe(false)
    applyGlass(readGlass())
    expect(document.documentElement.getAttribute('data-glass')).toBe('off')
  })

  it('preserves an explicit opt-in and migrates old off records to opaque layers', () => {
    window.localStorage.setItem('partner.glass', 'on')
    expect(readGlass()).toBe(true)
    applyGlass(readGlass())
    expect(document.documentElement.getAttribute('data-glass')).toBe('on')

    window.localStorage.setItem('partner.glass', 'off')
    expect(readGlass()).toBe(false)
    applyGlass(readGlass())
    expect(document.documentElement.getAttribute('data-glass')).toBe('off')
  })
})
