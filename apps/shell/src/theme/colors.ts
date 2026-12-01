/**
 * Colour math for themes: parsing, shading and WCAG contrast. Pure (no imports), so `colors.test.ts` runs it under
 * `node --test` and checks the bundled themes with it.
 */

/**
 * `#RGB`, `#RRGGBB` or `#RRGGBBAA` → `"R G B"` (alpha ignored, Tailwind supplies it).
 * Returns `null` for anything else so a malformed theme cannot blank the UI.
 */
export function hexToRgb(hex: string): string | null {
  const m = /^#?([0-9a-f]{3}|[0-9a-f]{6}|[0-9a-f]{8})$/i.exec(hex.trim());
  if (!m) {
    return null;
  }
  let h = m[1] ?? '';
  if (h.length === 3) {
    h = h
      .split('')
      .map((c) => c + c)
      .join('');
  }
  const r = parseInt(h.slice(0, 2), 16);
  const g = parseInt(h.slice(2, 4), 16);
  const b = parseInt(h.slice(4, 6), 16);
  return `${r} ${g} ${b}`;
}

/** Mixes a theme hex colour towards black/white (for hover/active shades); `amount` −1..1. */
export function shade(hex: string, amount: number): string {
  const rgb = hexToRgb(hex);
  if (!rgb) {
    return hex;
  }
  const [r, g, b] = rgb.split(' ').map(Number) as [number, number, number];
  const target = amount < 0 ? 0 : 255;
  const k = Math.min(1, Math.abs(amount));
  const mix = (c: number): number => Math.round(c + (target - c) * k);
  const to = (c: number): string => mix(c).toString(16).padStart(2, '0');
  return `#${to(r)}${to(g)}${to(b)}`;
}

/** WCAG relative luminance 0..1 of a hex colour (`0` for malformed input). */
export function luminance(hex: string): number {
  const rgb = hexToRgb(hex);
  if (!rgb) {
    return 0;
  }
  const [r, g, b] = rgb.split(' ').map((c) => {
    const v = Number(c) / 255;
    return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4;
  }) as [number, number, number];
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

/** `true` when text on this colour should be dark (light primaries such as white buttons). */
export function isLight(hex: string): boolean {
  return luminance(hex) > 0.4;
}

/** WCAG contrast ratio of two colours, 1..21. */
export function contrastRatio(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x) as [number, number];
  return (hi + 0.05) / (lo + 0.05);
}

/**
 * The text colour for a filled control: the theme background or white, whichever reads better on the fill. A mid
 * tone (Neon's violet, a club accent) gets dark text when white would fall under 4.5:1. When neither reaches 4.5:1
 * (a mid orange club accent in a light theme, whose background is pale too), the theme's `text` is tried as well.
 */
export function onColor(fill: string, bg: string, text?: string): string {
  const best = contrastRatio(bg, fill) >= contrastRatio('#FFFFFF', fill) ? bg : '#FFFFFF';
  if (!text || contrastRatio(best, fill) >= 4.5 || !hexToRgb(text)) {
    return best;
  }
  return contrastRatio(text, fill) > contrastRatio(best, fill) ? text : best;
}

/** `a` laid over `b` at `alpha` (0..1), as a hex colour: what a `bg-accent/20` tint looks like on a panel. */
export function mix(a: string, b: string, alpha: number): string {
  const ca = hexToRgb(a);
  const cb = hexToRgb(b);
  if (!ca || !cb) {
    return b;
  }
  const pa = ca.split(' ').map(Number);
  const pb = cb.split(' ').map(Number);
  const to = (i: number): string =>
    Math.round((pa[i] ?? 0) * alpha + (pb[i] ?? 0) * (1 - alpha))
      .toString(16)
      .padStart(2, '0');
  return `#${to(0)}${to(1)}${to(2)}`;
}

/**
 * `hex` moved in lightness only (towards white on dark panels, towards black on light ones) just far enough to reach
 * `min` against every panel; unchanged when it already does. The panels must all be dark or all be light.
 */
export function readableOn(hex: string, panels: readonly string[], min: number): string {
  if (!hexToRgb(hex) || panels.length === 0) {
    return hex;
  }
  const toward = isLight(panels[0] ?? '#000000') ? -1 : 1;
  for (let i = 0; i <= 50; i += 1) {
    const candidate = shade(hex, (toward * i) / 50);
    if (panels.every((p) => contrastRatio(candidate, p) >= min)) {
      return candidate;
    }
  }
  return toward < 0 ? '#000000' : '#FFFFFF';
}

/** Contrast a theme colour keeps as text (`text-accent`, `text-danger` …): AA with a little room for anti-aliasing. */
export const INK_CONTRAST = 5;

/** Strength of the translucent tints the UI puts behind coloured text (`bg-accent/15` badges, chips, alerts). */
export const INK_TINT = 0.2;

/**
 * The text shade of a theme colour (`--c-<key>-ink`, what `text-<key>` paints): the colour itself when it reads as
 * text on the background, the panels and its own {@link INK_TINT} tint on them; else lighter (dark themes) or darker
 * (light ones) until it does.
 */
export function ink(hex: string, bg: string, surface: string): string {
  return readableOn(hex, [bg, surface, mix(hex, surface, INK_TINT), mix(hex, bg, INK_TINT)], INK_CONTRAST);
}

/** The bright picture pixel a dark theme's grey text must still read over (a neon frame of the video, a lit sky). */
export const DARK_VEIL_PIXEL = '#A0A0A0';

/**
 * The least opacity of the background colour laid over a picture (`--veil-floor`, under every wallpaper veil) for the
 * theme's grey text to read at 4.5:1 over the picture: a light theme's dark text over the darkest club art (about
 * 80 %), a dark theme's light grey over a bright frame ({@link DARK_VEIL_PIXEL}, about 60–70 %: the Neon video and
 * bright club wallpapers put 2.5:1 under the shop's labels without it).
 */
export function veilFloor(bg: string, muted: string): number {
  const worst = isLight(bg) ? '#000000' : DARK_VEIL_PIXEL;
  for (let i = 0; i <= 100; i += 1) {
    if (contrastRatio(muted, mix(bg, worst, i / 100)) >= 4.5) {
      return i / 100;
    }
  }
  return 1;
}

/**
 * The least opacity of `line` (a text field's edge, `--field-edge`) at which it shows at `min` against every panel it
 * is drawn on: the edge is all that marks out an empty field (WCAG 1.4.11).
 */
export function edgeAlpha(line: string, panels: readonly string[], min = 3): number {
  for (let i = 0; i <= 100; i += 1) {
    if (panels.every((p) => contrastRatio(mix(line, p, i / 100), p) >= min)) {
      return i / 100;
    }
  }
  return 1;
}

/**
 * Non-text contrast (WCAG 1.4.11) the accent keeps as a line, a ring or an icon on the background and the panels:
 * focus rings, the active tab's bar, a selected seat's edge. A club accent that falls short (a pale orange in the
 * light theme) is moved in lightness until it does ({@link readableOn}).
 */
export const UI_CONTRAST = 3;

/** Contrast white text keeps on {@link solidFill}: AA with a little room for anti-aliasing. */
const SOLID_FILL_CONTRAST = 4.6;

/**
 * The fill for white text on a status colour (solid danger badges and buttons): the colour itself, darkened just
 * enough that white reaches {@link SOLID_FILL_CONTRAST}. Red keeps its white "destructive" label in every theme.
 */
export function solidFill(hex: string): string {
  for (let i = 0; i <= 50; i += 1) {
    const fill = shade(hex, -i / 50);
    if (contrastRatio('#FFFFFF', fill) >= SOLID_FILL_CONTRAST) {
      return fill;
    }
  }
  return '#000000';
}
