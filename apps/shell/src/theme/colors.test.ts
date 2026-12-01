/** `pnpm --filter @clubshell/shell test` (Node's own runner, which strips the types itself). */
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { describe, it } from 'node:test';
import {
  contrastRatio,
  ink,
  INK_TINT,
  mix,
  onColor,
  readableOn,
  shade,
  solidFill,
  UI_CONTRAST,
  veilFloor,
} from './colors.ts';

const WHITE = '#FFFFFF';

describe('contrastRatio', () => {
  it('spans 1 to 21', () => {
    assert.equal(Math.round(contrastRatio('#FFFFFF', '#000000')), 21);
    assert.equal(contrastRatio('#7D8A96', '#7D8A96'), 1);
    assert.equal(contrastRatio('#07090C', '#E8F1F6'), contrastRatio('#E8F1F6', '#07090C'));
  });
});

describe('onColor', () => {
  it('puts the dark background on light and mid fills, white on dark ones', () => {
    assert.equal(onColor('#F4F4F5', '#07090C'), '#07090C'); // Obsidian's white primary
    assert.equal(onColor('#A855F7', '#07060F'), '#07060F'); // Neon's violet: white would be 3.96:1
    assert.equal(onColor('#1E3A8A', '#07090C'), WHITE); // a dark club accent
  });
});

describe('solidFill', () => {
  it('darkens a status colour only as far as white text needs', () => {
    for (const hex of ['#EF4444', '#FB7185', '#22C55E', '#F0ABFC']) {
      const fill = solidFill(hex);
      assert.ok(contrastRatio(WHITE, fill) >= 4.6, `${hex} → ${fill}`);
      assert.ok(
        contrastRatio(WHITE, shade(fill, 0.04)) < 4.6 || fill === hex,
        `${hex} → ${fill} is darker than needed`,
      );
    }
  });

  it('leaves a colour that already carries white text alone', () => {
    assert.equal(solidFill('#7F1D1D'), '#7f1d1d');
  });
});

/** The bundled theme files, as the Agent ships them. */
const themes = ['default', 'light', 'neon'].map(
  (name) =>
    JSON.parse(readFileSync(new URL(`../../../../config/themes/${name}.json`, import.meta.url), 'utf8')) as {
      name: string;
      colors: Record<'bg' | 'surface' | 'primary' | 'accent' | 'text' | 'muted' | 'danger' | 'success', string>;
    },
);

describe('bundled themes', () => {
  for (const { name, colors: c } of themes) {
    it(`${name}: text and muted read on every panel`, () => {
      for (const panel of [c.bg, c.surface]) {
        assert.ok(contrastRatio(c.text, panel) >= 7, `${name} text`);
        // 6:1 rather than 4.5: muted also sits on tinted badges and on glass over a wallpaper.
        assert.ok(contrastRatio(c.muted, panel) >= 6, `${name} muted ${contrastRatio(c.muted, panel).toFixed(2)}`);
        for (const key of ['accent', 'danger', 'success'] as const) {
          assert.ok(contrastRatio(c[key], panel) >= 4.5, `${name} ${key} as text`);
        }
      }
    });

    it(`${name}: labels on filled controls reach AA`, () => {
      for (const key of ['primary', 'accent'] as const) {
        const fill = c[key];
        assert.ok(contrastRatio(onColor(fill, c.bg), fill) >= 4.5, `${name} on-${key}`);
      }
      assert.ok(contrastRatio(WHITE, solidFill(c.danger)) >= 4.6, `${name} danger-solid`);
    });
  }
});

/** Club accents an owner might pick (`club.accent` wins over the theme's own). */
const CLUB_ACCENTS = ['#FF8A3D', '#FACC15', '#22D3EE', '#1E3A8A', '#E11D48', '#FFFFFF'];

describe('text shades and the accent in every theme (themePalette)', () => {
  for (const { name, colors: c } of themes) {
    it(`${name}: coloured text reads on the panels and on its own tint`, () => {
      for (const key of ['primary', 'accent', 'danger', 'success'] as const) {
        const shadeOf = ink(c[key], c.bg, c.surface);
        for (const panel of [c.bg, c.surface, mix(c[key], c.surface, INK_TINT), mix(c[key], c.bg, INK_TINT)]) {
          assert.ok(contrastRatio(shadeOf, panel) >= 4.5, `${name} ${key}-ink ${shadeOf} on ${panel}`);
        }
      }
    });

    it(`${name}: any club accent shows as a line, carries its label and reads as text`, () => {
      for (const club of CLUB_ACCENTS) {
        const accent = readableOn(club, [c.bg, c.surface], UI_CONTRAST);
        for (const panel of [c.bg, c.surface]) {
          assert.ok(contrastRatio(accent, panel) >= UI_CONTRAST, `${name} ${club} → ${accent} as a ring`);
          assert.ok(contrastRatio(ink(accent, c.bg, c.surface), panel) >= 4.5, `${name} ${club} as text`);
        }
        assert.ok(contrastRatio(onColor(accent, c.bg, c.text), accent) >= 4.5, `${name} on ${club} → ${accent}`);
      }
    });

    it(`${name}: grey text reads over the darkest picture behind the veil floor`, () => {
      const floor = veilFloor(c.bg, c.muted);
      if (floor > 0) {
        assert.ok(contrastRatio(c.muted, mix(c.bg, '#000000', floor)) >= 4.5, `${name} floor ${floor}`);
      }
    });
  }

  it('leaves colours that already read alone and moves the others in lightness only', () => {
    assert.equal(readableOn('#9ADFFF', ['#07090C', '#0D1117'], UI_CONTRAST), '#9adfff');
    assert.equal(ink('#22C55E', '#07090C', '#0D1117'), '#22c55e');
    // Obsidian's red on a `bg-danger/15` alert was 4.1:1: a lighter red, not another hue.
    assert.equal(ink('#EF4444', '#07090C', '#0D1117'), '#f26666');
    assert.equal(veilFloor('#07090C', '#9AA6B2'), 0.67);
    assert.ok(veilFloor('#EEF2F6', '#465363') > 0.5);
  });

  it('a mid fill that neither the background nor white can label gets the theme text', () => {
    // A pale orange club accent in the light theme: white 2.4:1, the pale background 2.2:1.
    assert.equal(onColor('#FF8A3D', '#EEF2F6', '#0F172A'), '#0F172A');
    assert.equal(onColor('#FF8A3D', '#EEF2F6'), WHITE);
  });
});
