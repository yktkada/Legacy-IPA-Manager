import { cloneBuiltInTargets } from '../core/targets.ts';
import { type TargetProfile } from '../core/types.ts';

export type Lang = 'zh' | 'en';
export type Theme = 'light' | 'dark' | 'system';

const KEY_TARGETS = 'cydl.targets.v1';
const KEY_ACTIVE_TARGET = 'cydl.activeTarget.v1';
const KEY_LANG = 'cydl.lang.v1';
const KEY_THEME = 'cydl.theme.v1';

export function loadTargets(): TargetProfile[] {
  try {
    const raw = localStorage.getItem(KEY_TARGETS);
    if (!raw) return cloneBuiltInTargets();
    const parsed = JSON.parse(raw);
    if (!Array.isArray(parsed) || parsed.length === 0) return cloneBuiltInTargets();
    return parsed.filter((x) => x && typeof x.id === 'string' && typeof x.iosVersion === 'string');
  } catch {
    return cloneBuiltInTargets();
  }
}

export function saveTargets(targets: readonly TargetProfile[]): void {
  try {
    localStorage.setItem(KEY_TARGETS, JSON.stringify(targets));
  } catch {
    // ignore quota errors
  }
}

export function loadActiveTargetId(targets: readonly TargetProfile[]): string {
  try {
    const id = localStorage.getItem(KEY_ACTIVE_TARGET);
    if (id && targets.some((t) => t.id === id)) return id;
  } catch {
    // ignore
  }
  return targets[0]?.id ?? '';
}

export function saveActiveTargetId(id: string): void {
  try {
    localStorage.setItem(KEY_ACTIVE_TARGET, id);
  } catch {
    // ignore
  }
}

export function loadLang(): Lang {
  try {
    const v = localStorage.getItem(KEY_LANG);
    if (v === 'zh' || v === 'en') return v;
  } catch {
    // ignore
  }
  return 'zh';
}

export function saveLang(lang: Lang): void {
  try {
    localStorage.setItem(KEY_LANG, lang);
  } catch {
    // ignore
  }
}

export function loadTheme(): Theme {
  try {
    const v = localStorage.getItem(KEY_THEME);
    if (v === 'light' || v === 'dark' || v === 'system') return v;
  } catch {
    // ignore
  }
  return 'system';
}

export function saveTheme(theme: Theme): void {
  try {
    localStorage.setItem(KEY_THEME, theme);
  } catch {
    // ignore
  }
}

export function applyTheme(theme: Theme): void {
  const prefersDark = window.matchMedia?.('(prefers-color-scheme: dark)').matches ?? false;
  const resolved = theme === 'system' ? (prefersDark ? 'dark' : 'light') : theme;
  document.documentElement.dataset.theme = resolved;
}
