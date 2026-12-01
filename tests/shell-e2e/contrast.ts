/**
 * WCAG contrast of every visible text on the page, measured against the pixels under it: the page is shot once with
 * every glyph made transparent, and each text's colour (with its opacity) is compared with the background it
 * covers there. That holds for text on glass, gradients and pictures as well as on flat panels. Used by
 * `contrast.spec.ts` (the Shell) and `admin/contrast.spec.ts` (the console).
 *
 * A text passes at 4.5:1, or 3:1 when large (24 px, or 18.66 px bold). Over an even background the darkest tenth of
 * the pixels under it counts; over an uneven one (a picture) the median, so one bright speck does not fail a label.
 * Disabled controls are exempt (WCAG 1.4.3); placeholders need 3:1.
 */
import type { Page } from '@playwright/test';

export interface ContrastMiss {
  text: string;
  ratio: number;
  need: number;
  where: string;
}

const HIDE_TEXT = `*,*::before,*::after{color:transparent!important;-webkit-text-fill-color:transparent!important;caret-color:transparent!important;text-decoration-color:transparent!important}
::placeholder{color:transparent!important;-webkit-text-fill-color:transparent!important}`;

interface Sample {
  text: string;
  where: string;
  kind: 'text' | 'placeholder' | 'disabled';
  color: [number, number, number, number];
  opacity: number;
  large: boolean;
  rects: [number, number, number, number][];
}

/** Texts on the page under their bar, as `text (ratio < need) @ element`. */
export async function contrastMisses(page: Page): Promise<ContrastMiss[]> {
  const samples = await page.evaluate(collect);
  const style = await page.addStyleTag({ content: HIDE_TEXT });
  const shot = await page.screenshot({ animations: 'disabled' });
  await style.evaluate((node) => node.remove());
  return page.evaluate(measure, { png: shot.toString('base64'), samples });
}

/** Runs in the page: every visible, unobscured text node's colour, size and boxes. */
function collect(): Sample[] {
  const parse = (c: string): [number, number, number, number] => {
    const probe = document.createElement('canvas').getContext('2d')!;
    probe.fillStyle = '#000';
    probe.fillStyle = c;
    const v = probe.fillStyle;
    const hex = /^#([0-9a-f]{6})$/i.exec(v);
    if (hex) {
      const h = hex[1]!;
      return [parseInt(h.slice(0, 2), 16), parseInt(h.slice(2, 4), 16), parseInt(h.slice(4, 6), 16), 1];
    }
    const p = (/\(([^)]+)\)/.exec(v)?.[1] ?? '0,0,0,0')
      .split(/[ ,/]+/)
      .filter(Boolean)
      .map(Number);
    return [p[0] ?? 0, p[1] ?? 0, p[2] ?? 0, p[3] ?? 1];
  };
  const opacity = (el: Element): number => {
    let o = 1;
    for (let n: Element | null = el; n; n = n.parentElement) o *= Number(getComputedStyle(n).opacity);
    return o;
  };
  const describe = (el: Element): string => {
    const tid = el.closest('[data-testid]')?.getAttribute('data-testid');
    const cls = (typeof el.className === 'string' ? el.className : '').split(/\s+/).slice(0, 5).join('.');
    return `${tid ? `[${tid}] ` : ''}${el.tagName.toLowerCase()}${cls ? `.${cls}` : ''}`;
  };
  const onTop = (el: Element, r: { left: number; top: number; width: number; height: number }): boolean => {
    const x = r.left + r.width / 2;
    const y = r.top + r.height / 2;
    if (x < 0 || y < 0 || x >= innerWidth || y >= innerHeight) return false;
    const hit = document.elementFromPoint(x, y);
    return Boolean(hit && (hit === el || el.contains(hit) || hit.contains(el)));
  };
  const large = (cs: CSSStyleDeclaration): boolean => {
    const size = parseFloat(cs.fontSize);
    return size >= 24 || (size >= 18.66 && Number(cs.fontWeight) >= 700);
  };
  const out: Sample[] = [];
  const seen = new Map<Element, Sample>();
  const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  for (let t = walker.nextNode(); t; t = walker.nextNode()) {
    const el = t.parentElement;
    if (!el || !t.nodeValue?.trim() || el.closest('svg,script,style,[aria-hidden="true"]')) continue;
    const cs = getComputedStyle(el);
    if (cs.visibility !== 'visible') continue;
    const range = document.createRange();
    range.selectNodeContents(t);
    const rects = [...range.getClientRects()].filter(
      (r) => r.width >= 1 && r.height >= 4 && r.bottom > 0 && r.right > 0 && r.top < innerHeight && r.left < innerWidth,
    );
    const first = rects[0];
    if (!first || !onTop(el, first)) continue;
    const color = parse(cs.webkitTextFillColor || cs.color);
    const o = opacity(el);
    if (color[3] === 0 || o < 0.05) continue;
    const boxes = rects.map((r) => [r.left, r.top, r.width, r.height] as [number, number, number, number]);
    const known = seen.get(el);
    if (known) {
      known.rects.push(...boxes);
      continue;
    }
    const sample: Sample = {
      text: t.nodeValue.trim().slice(0, 60),
      where: describe(el),
      kind: el.closest(':disabled,[aria-disabled="true"]') ? 'disabled' : 'text',
      color,
      opacity: o,
      large: large(cs),
      rects: boxes,
    };
    seen.set(el, sample);
    out.push(sample);
  }
  for (const el of document.querySelectorAll<HTMLInputElement | HTMLTextAreaElement>('input,textarea')) {
    if (el.value || !el.placeholder || ['checkbox', 'radio', 'range', 'hidden'].includes(el.type)) continue;
    const r = el.getBoundingClientRect();
    if (r.width < 8 || !onTop(el, r)) continue;
    const cs = getComputedStyle(el);
    const size = parseFloat(cs.fontSize);
    const left = r.left + parseFloat(cs.paddingLeft) + parseFloat(cs.borderLeftWidth);
    const height = Math.min(r.height - 4, size * 1.2);
    const width = Math.min(r.right - left - 8, (el.placeholder.length * size) / 1.8);
    out.push({
      text: `placeholder: ${el.placeholder.slice(0, 48)}`,
      where: describe(el),
      kind: el.disabled ? 'disabled' : 'placeholder',
      color: parse(getComputedStyle(el, '::placeholder').color),
      opacity: opacity(el),
      large: false,
      rects: [[left, r.top + (r.height - height) / 2, Math.max(4, width), height]],
    });
  }
  return out;
}

/** Runs in the page: each sample against the text-less screenshot. */
async function measure({ png, samples }: { png: string; samples: Sample[] }): Promise<ContrastMiss[]> {
  const lin = (v: number): number => {
    const c = v / 255;
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  };
  const lum = (r: number, g: number, b: number): number => 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
  const bitmap = await createImageBitmap(await (await fetch(`data:image/png;base64,${png}`)).blob());
  const canvas = new OffscreenCanvas(bitmap.width, bitmap.height);
  const ctx = canvas.getContext('2d', { willReadFrequently: true })!;
  ctx.drawImage(bitmap, 0, 0);
  const scale = bitmap.width / innerWidth;
  const misses: ContrastMiss[] = [];
  for (const s of samples) {
    if (s.kind === 'disabled') continue;
    const ratios: number[] = [];
    const a = s.color[3] * s.opacity;
    for (const [x, y, w, h] of s.rects) {
      const x0 = Math.max(0, Math.floor(x * scale));
      const y0 = Math.max(0, Math.floor(y * scale));
      const x1 = Math.min(bitmap.width, Math.ceil((x + w) * scale));
      const y1 = Math.min(bitmap.height, Math.ceil((y + h) * scale));
      if (x1 <= x0 || y1 <= y0) continue;
      const px = ctx.getImageData(x0, y0, x1 - x0, y1 - y0).data;
      const step = Math.max(1, Math.floor(px.length / 4 / 3000));
      for (let i = 0; i < px.length / 4; i += step) {
        const [r, g, b] = [px[i * 4]!, px[i * 4 + 1]!, px[i * 4 + 2]!];
        const fg = lum(s.color[0] * a + r * (1 - a), s.color[1] * a + g * (1 - a), s.color[2] * a + b * (1 - a));
        const bg = lum(r, g, b);
        ratios.push((Math.max(fg, bg) + 0.05) / (Math.min(fg, bg) + 0.05));
      }
    }
    if (ratios.length === 0) continue;
    ratios.sort((p, q) => p - q);
    const even = ratios[ratios.length - 1]! / ratios[0]! <= 1.3;
    const ratio = ratios[Math.floor(ratios.length * (even ? 0.1 : 0.5))]!;
    const need = s.kind === 'placeholder' || s.large ? 3 : 4.5;
    if (ratio < need) misses.push({ text: s.text, ratio: Math.round(ratio * 100) / 100, need, where: s.where });
  }
  return misses;
}

/** One line per miss, for an assertion message. */
export function report(misses: ContrastMiss[]): string {
  return misses.map((m) => `${m.ratio} < ${m.need}: «${m.text}» @ ${m.where}`).join('\n');
}
