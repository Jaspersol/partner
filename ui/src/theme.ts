/**
 * Theme is pure frontend: it never reaches the API. The choice is remembered per machine, and `auto` leaves the
 * decision to the OS via the token selectors in styles.css.
 */

import { t } from './i18n'

export type Theme = 'auto' | 'light' | 'dark'

const THEME_KEY = 'partner.theme'
const ORDER: Theme[] = ['auto', 'light', 'dark']

export function readTheme(): Theme {
  try {
    const stored = window.localStorage.getItem(THEME_KEY)
    return ORDER.find((candidate) => candidate === stored) ?? 'auto'
  } catch {
    return 'auto'
  }
}

export function applyTheme(theme: Theme): void {
  if (theme === 'auto') {
    document.documentElement.removeAttribute('data-theme')
  } else {
    document.documentElement.setAttribute('data-theme', theme)
  }

  try {
    window.localStorage.setItem(THEME_KEY, theme)
  } catch {
    // A sandboxed context without storage still gets the theme for this session.
  }
}

export function nextTheme(theme: Theme): Theme {
  return ORDER[(ORDER.indexOf(theme) + 1) % ORDER.length] ?? 'auto'
}

export function themeLabel(theme: Theme): string {
  return t(`theme.${theme}`)
}

/** Optional frosted glass, stored per machine and expressed as an attribute consumed by the token sheet. */
const GLASS_KEY = 'partner.glass'

export function readGlass(): boolean {
  try {
    return window.localStorage.getItem(GLASS_KEY) === 'on'
  } catch {
    return false
  }
}

export function applyGlass(enabled: boolean): void {
  if (enabled) {
    document.documentElement.setAttribute('data-glass', 'on')
  } else {
    document.documentElement.setAttribute('data-glass', 'off')
  }

  try {
    window.localStorage.setItem(GLASS_KEY, enabled ? 'on' : 'off')
  } catch {
    // Without storage it still applies for this session.
  }
}
