/**
 * Theme loading and application. A `Theme` (contracts, `themes\<name>.json`) is written to CSS variables on
 * `:root`: `--c-<name>: R G B` (so Tailwind opacity modifiers work), `--radius`, `--font`, `--blur`, plus
 * `data-theme` / `data-animations` attributes that `animations.css` keys off and `data-glass` (blur > 0) for
 * translucent panels.
 */
import type { Theme, ThemeColors } from '@clubshell/contracts';
import { api } from '@/lib/tauri';
import {
  edgeAlpha,
  hexToRgb,
  ink,
  isLight,
  mix,
  onColor,
  readableOn,
  shade,
  solidFill,
  UI_CONTRAST,
  veilFloor,
} from './colors';
import { displayFontStack } from '@/lib/look';

export { contrastRatio, hexToRgb, isLight, luminance, onColor, shade, solidFill } from './colors';

/** Alias kept for the module contract. */
export type ThemeDef = Theme;

/** `config/themes/default.json`. */
export const DEFAULT_THEME: Theme = {
  version: 1,
  name: 'default',
  displayName: 'ClubShell Obsidian',
  colors: {
    bg: '#07090C',
    surface: '#0D1117',
    primary: '#F4F4F5',
    accent: '#9ADFFF',
    text: '#E8F1F6',
    muted: '#9AA6B2',
    danger: '#EF4444',
    success: '#22C55E',
  },
  radius: 10,
  font: 'Inter',
  backgroundVideo: null,
  // No wallpaper: every screen sits on the plain background (see Background). A club that wants its own picture
  // behind every screen still sets one here.
  wallpaper: null,
  blur: 0,
  animations: true,
};

/** `config/themes/neon.json`. */
export const NEON_THEME: Theme = {
  version: 1,
  name: 'neon',
  displayName: 'Neon Night',
  colors: {
    bg: '#07060F',
    surface: '#120F24',
    primary: '#A855F7',
    accent: '#F0ABFC',
    text: '#FAF5FF',
    muted: '#B2ABD6',
    danger: '#FB7185',
    success: '#34D399',
  },
  radius: 16,
  font: 'Rajdhani',
  backgroundVideo: 'themes/assets/neon-loop.mp4',
  wallpaper: 'themes/assets/neon-wallpaper.jpg',
  blur: 20,
  animations: true,
};

/** `config/themes/light.json`: a light theme for daylight halls — dark text on a pale background. */
export const LIGHT_THEME: Theme = {
  version: 1,
  name: 'light',
  displayName: 'Daylight',
  colors: {
    bg: '#EEF2F6',
    surface: '#FFFFFF',
    primary: '#0F172A',
    accent: '#0369A1',
    text: '#0F172A',
    muted: '#465363',
    danger: '#B91C1C',
    success: '#166534',
  },
  radius: 12,
  font: 'Inter',
  backgroundVideo: null,
  wallpaper: null,
  blur: 0,
  animations: true,
};

/** Themes bundled with the shell (fallback when the Agent data dir has none). */
export const builtinThemes: Readonly<Record<string, Theme>> = {
  default: DEFAULT_THEME,
  light: LIGHT_THEME,
  neon: NEON_THEME,
};

/** Names of the bundled themes. */
export const BUILTIN_THEME_NAMES: readonly string[] = Object.keys(builtinThemes);

/** Colour keys in the order they are written to CSS. */
export const THEME_COLOR_KEYS: readonly (keyof ThemeColors)[] = [
  'bg',
  'surface',
  'primary',
  'accent',
  'text',
  'muted',
  'danger',
  'success',
];

/** Type guard for a `Theme` object read from JSON. */
export function isTheme(value: unknown): value is Theme {
  if (typeof value !== 'object' || value === null) {
    return false;
  }
  const t = value as { name?: unknown; colors?: unknown };
  if (typeof t.name !== 'string' || typeof t.colors !== 'object' || t.colors === null) {
    return false;
  }
  const colors = t.colors as Record<string, unknown>;
  return THEME_COLOR_KEYS.every((k) => typeof colors[k] === 'string');
}

/** Fills missing optional fields from {@link DEFAULT_THEME}. */
export function normalizeTheme(theme: Theme): Theme {
  return {
    ...DEFAULT_THEME,
    ...theme,
    colors: { ...DEFAULT_THEME.colors, ...theme.colors },
    radius: Number.isFinite(theme.radius) ? theme.radius : DEFAULT_THEME.radius,
    blur: Number.isFinite(theme.blur) ? theme.blur : DEFAULT_THEME.blur,
    font: theme.font.trim().length > 0 ? theme.font : DEFAULT_THEME.font,
    animations: theme.animations !== false,
  };
}

/** Theme currently applied to the document (or `null` before the first `applyTheme`). */
let current: Theme | null = null;

/** The club's accent from the admin console (`ShellSettings.club.accent`); wins over every theme's own accent. */
let accentOverride: string | null = null;

/** Sets (or clears with `null`) the club accent and re-applies the current theme. Invalid colours are ignored. */
export function setAccentOverride(hex: string | null | undefined): void {
  const next = hex && hexToRgb(hex) ? hex : null;
  if (next === accentOverride) {
    return;
  }
  accentOverride = next;
  if (current) {
    applyTheme(current);
  }
}

/**
 * The owner's headings font (D-105, `shell.club.look.font`): one of the bundled display fonts on `--font-display`;
 * `null` — the stylesheet's own (Unbounded).
 */
export function setDisplayFont(font: string | null | undefined): void {
  if (typeof document === 'undefined') {
    return;
  }
  const root = document.documentElement;
  if (!font || font === 'unbounded') {
    root.style.removeProperty('--font-display');
  } else {
    root.style.setProperty('--font-display', displayFontStack(font));
  }
}

/** The theme last passed to {@link applyTheme}. */
export function currentTheme(): Theme | null {
  return current;
}

/** Theme colours that also have a text shade (`--c-<key>-ink`, painted by `text-<key>`). */
const INK_KEYS = ['primary', 'accent', 'danger', 'success'] as const;

/**
 * Every `--c-*` colour of a palette (CSS name without `--c-` → hex): the eight theme colours, the accent moved in
 * lightness until it shows as a line or a ring ({@link UI_CONTRAST}: a club accent need not suit the theme), the
 * primary's hover/active shades, the labels on filled controls, the solid danger fill and the text shades of the
 * coloured keys ({@link ink}).
 */
export function themePalette(c: ThemeColors): Record<string, string> {
  const accent = readableOn(c.accent, [c.bg, c.surface], UI_CONTRAST);
  const colors: ThemeColors = { ...c, accent };
  const out: Record<string, string> = { ...colors };
  // Light primaries (white buttons) darken on hover; dark ones lighten. Text on them flips likewise.
  const dir = isLight(colors.primary) ? -1 : 1;
  out['primary-hover'] = shade(colors.primary, 0.1 * dir);
  out['primary-active'] = shade(colors.primary, 0.2 * dir);
  for (const key of ['primary', 'accent'] as const) {
    out[`on-${key}`] = onColor(colors[key], colors.bg, colors.text);
  }
  out['danger-solid'] = solidFill(colors.danger);
  for (const key of INK_KEYS) {
    out[`${key}-ink`] = ink(colors[key], colors.bg, colors.surface);
  }
  return out;
}

/** Writes the theme to `:root` CSS variables and data attributes. Safe to call repeatedly. */
export function applyTheme(theme: Theme): void {
  const base = normalizeTheme(theme);
  current = base;
  const t = accentOverride ? { ...base, colors: { ...base.colors, accent: accentOverride } } : base;
  if (typeof document === 'undefined') {
    return;
  }
  const root = document.documentElement;
  const colors = { ...t.colors };
  for (const key of THEME_COLOR_KEYS) {
    if (!hexToRgb(colors[key])) {
      colors[key] = DEFAULT_THEME.colors[key];
    }
  }
  for (const [name, hex] of Object.entries(themePalette(colors))) {
    const rgb = hexToRgb(hex);
    if (rgb) {
      root.style.setProperty(`--c-${name}`, rgb);
    }
  }
  root.style.setProperty('--veil-floor', String(veilFloor(colors.bg, colors.muted)));
  // A text field's edge (`.field`) at 3:1 on the panels and on its own recessed well (`bg` at 55 % on the panel).
  root.style.setProperty(
    '--field-edge',
    String(edgeAlpha(colors.text, [colors.surface, colors.bg, mix(colors.bg, colors.surface, 0.55)], UI_CONTRAST)),
  );
  root.style.setProperty('--radius', `${t.radius}px`);
  root.style.setProperty('--font', `"${t.font.replace(/"/g, '')}"`);
  root.style.setProperty('--blur', `${t.blur}px`);
  root.dataset['theme'] = t.name;
  // Blurred, translucent panels only when the theme asks for them (see `.glass` in tokens.css).
  root.toggleAttribute('data-glass', t.blur > 0);
  root.dataset['animations'] = t.animations ? 'true' : 'false';
  // A light background (the light theme): light form controls and softer shadows (`[data-light]` in tokens.css).
  const light = isLight(t.colors.bg);
  root.classList.toggle('dark', !light);
  root.toggleAttribute('data-light', light);
  const meta = document.querySelector<HTMLMetaElement>('meta[name="theme-color"]');
  if (meta) {
    meta.content = t.colors.bg;
  }
}

/**
 * Loads a theme by name via `settings_get_theme` (Agent data dir, falls back to the embedded default on the
 * Rust side); if that fails, the bundled theme of the same name, else {@link DEFAULT_THEME}.
 */
export async function loadTheme(name: string): Promise<Theme> {
  try {
    const theme = await api.settings.getTheme(name);
    if (isTheme(theme)) {
      return normalizeTheme(theme);
    }
  } catch {
    // fall through to the bundled copy
  }
  return builtinThemes[name] ?? DEFAULT_THEME;
}

/** Lists installed theme names (`settings_list_themes`), falling back to the bundled ones. */
export async function listThemes(): Promise<string[]> {
  try {
    const names = await api.settings.listThemes();
    return names.length > 0 ? names : [...BUILTIN_THEME_NAMES];
  } catch {
    return [...BUILTIN_THEME_NAMES];
  }
}

/** Loads and applies a theme in one step; returns the theme applied. */
export async function switchTheme(name: string): Promise<Theme> {
  const theme = await loadTheme(name);
  applyTheme(theme);
  return theme;
}
