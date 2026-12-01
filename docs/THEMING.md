# ClubShell — Theming

Status: descriptive. The schema is the `Theme` record in `src/ClubShell.Contracts/Pc/PcInfo.cs`
(mirrored to `crates/protocol` and `packages/contracts-ts`); `ARCHITECTURE.md` §12.4 is the normative
file layout. This document explains how a theme file becomes pixels.

A theme is one JSON file, `C:\ProgramData\ClubShell\themes\<name>.json`. The Shell reads it
(`settings_get_theme`), turns the palette into CSS custom properties on `<html>`, and Tailwind utilities
read those properties. Switching themes never reloads the page.

---

## 1. Theme file schema

`Theme` (C# record, camelCase on the wire):

| Field | Type | Required | Default (`normalizeTheme`) | Meaning |
|-------|------|----------|-----------------------------|---------|
| `version` | `int` | yes | `1` | Schema version. Only `1` exists. |
| `name` | `string` | yes | — | Theme id; **must equal the file name** without `.json`. Bare name only (no `/`, `\`, `.`) — `ShellConfig::validate` and `validate::bare_name` reject anything else. A mismatch is logged by `load_theme` but the file is still used. |
| `displayName` | `string` | yes | — | Human-readable name shown in the picker. |
| `colors` | `ThemeColors` | yes | default palette per key | Eight colours, each `#RRGGBB` or `#RRGGBBAA` (`#RGB` is also accepted by `hexToRgb`). Alpha is ignored; Tailwind supplies opacity. |
| `colors.bg` | hex | yes | `#07090C` | Page background. |
| `colors.surface` | hex | yes | `#0D1117` | Cards, panels, popovers (`.glass`, `.glass-strong`). |
| `colors.primary` | hex | yes | `#F4F4F5` | Primary actions, focus ring, selection. Text on it is `--c-on-primary`: the theme `bg` or white, whichever has the higher contrast on the fill (`onColor`). |
| `colors.accent` | hex | yes | `#9ADFFF` | The one colour in the chrome: focus brackets, active nav rail, the `cta` button, grid, bonuses, booked seats, timer warning. Text on it is `--c-on-accent`, chosen the same way. |
| `colors.text` | hex | yes | `#E8F1F6` | Primary text. |
| `colors.muted` | hex | yes | `#8B98A5` | Secondary text, scrollbars. Keep it at 6:1 or more on `surface`: it also sits on tinted badges and on glass over a wallpaper, where it loses about a quarter of that. |
| `colors.danger` | hex | yes | `#EF4444` | Errors, session timer warning/critical. Solid danger badges and buttons fill with `--c-danger-solid`, this colour darkened until white text on it reaches 4.6:1 (`solidFill`). |
| `colors.success` | hex | yes | `#22C55E` | Success states. |
| `radius` | `int` px | yes | `10` | Base corner radius; Tailwind derives `sm`/`md`/`lg`/`xl`/`2xl` from it. |
| `font` | `string` | yes | `"Inter"` | Font family name; falls back to the bundled `Inter Variable` (`@fontsource-variable/inter`, so the default renders the same on a PC that never had Inter installed), then `system-ui`, `Segoe UI`, `sans-serif`. Empty → default. |
| `backgroundVideo` | `string \| null` | no | `null` | Looping muted video behind the UI. Path relative to the data directory (`themes/assets/…`) or absolute URL. |
| `wallpaper` | `string \| null` | no | `null` | Still image behind the UI (also the video poster). Same path rules. `null` = the plain `bg` backdrop (see §3). |
| `blur` | `int` px | yes | `0` | `0` = flat, opaque panels (the default). Above `0` the theme opts into translucent panels: `applyTheme` sets `data-glass` and `.glass` / `.glass-strong` blur what is behind them by this much. Also softens the veil over a wallpaper. |
| `animations` | `bool` | yes | `true` | `false` sets `data-animations="false"`, which turns off every CSS animation/transition (`animations.css`) and framer-motion durations. |

Unknown keys are ignored on read. Missing optional fields are filled by `normalizeTheme` in
`apps/shell/src/theme/themes.ts`; a malformed colour never blanks the UI (`hexToRgb` returns `null` and
the default colour for that key is used).

Validation on the Rust side (`commands/settings.rs`): a missing or invalid file falls back to the embedded
`config/themes/default.json` (`DEFAULT_THEME_JSON`, `default_theme()`), because the kiosk must always
have a theme. On the Agent side (`PolicyHandlers.SetAsync`, the `settings.set` handler) `settings.set{theme}` is rejected with
`validation` unless the name is ≤ 64 characters, has no invalid file-name characters and is listed in
`ShellSettingsStore.AvailableThemes` (files under `paths.themes` plus the configured theme).

---

## 2. From JSON to CSS

### 2.1 Colours → `--c-*` RGB triplets

`applyTheme(theme)` (`theme/themes.ts`) writes, for each key in `THEME_COLOR_KEYS`
(`bg, surface, primary, accent, text, muted, danger, success`):

```
--c-<key>: R G B        e.g. --c-primary: 59 130 246
```

plus two derived shades: `--c-primary-hover` (`shade(primary, +0.12)`, mixed towards white) and
`--c-primary-active` (`shade(primary, −0.12)`, towards black). Space-separated channels are the trick
that makes Tailwind opacity modifiers work:

```ts
// tailwind.config.ts
const themeColor = (name: string): string => `rgb(var(--c-${name}) / <alpha-value>)`;
colors: { bg: themeColor('bg'), surface: themeColor('surface'), primary: themeColor('primary'),
          accent: themeColor('accent'), text: themeColor('text'), muted: themeColor('muted'),
          danger: themeColor('danger'), success: themeColor('success') }
```

So `bg-primary/50` compiles to `rgb(var(--c-primary) / 0.5)` and follows the active theme. Plain CSS in
`tokens.css` / `animations.css` uses the same variables (`rgb(var(--c-surface) / 0.6)`, glow shadows,
scrollbar colours). `tokens.css` defines the defaults on `:root` so the boot splash is already themed
before the first `applyTheme`.

The whole set is `themePalette(colors)` (`theme/themes.ts`, colour math in `theme/colors.ts`), which keeps every
pair readable whatever the theme file or the club's accent:

| Variable | What it is |
|----------|------------|
| `--c-accent` | the accent (the club's, `club.accent`, wins), moved in lightness only until it shows at 3:1 on `bg` and `surface` as a line, a ring or an icon (`readableOn`, WCAG 1.4.11): a pale orange club accent in the light theme becomes a deeper orange |
| `--c-on-primary`, `--c-on-accent` | the label on a fill: the theme `bg` or white, whichever reads better; the theme `text` when neither reaches 4.5:1 (`onColor`) |
| `--c-danger-solid` | danger darkened until white text reaches 4.6:1 (`solidFill`) |
| `--c-primary-ink`, `--c-accent-ink`, `--c-danger-ink`, `--c-success-ink` | the colour as **text**: moved in lightness until it reads at 4.6:1 on `bg`, `surface` and its own 20 % tint (`ink`). Tailwind's `textColor` maps `text-primary`, `text-accent`, `text-danger`, `text-success` to these; fills (`bg-*`) and lines (`border-*`) keep the colour itself |
| `--veil-floor` | an even layer of `bg` under every wallpaper veil (`veil()` in `lib/look.ts`, the top bar's scrim): `0` in a dark theme; in a light one the opacity at which `muted` reads at 4.5:1 over a black picture (`veilFloor`, about 0.8 for Daylight), so dark text never lands on dark club art |
| `--field-edge` | the opacity of `text` for a text field's edge (`.field`): 3:1 on the panels (`edgeAlpha`, WCAG 1.4.11) |

### 2.2 Radius, font, blur

| Theme field | CSS variable | Tailwind |
|-------------|--------------|----------|
| `radius` | `--radius: <n>px` | `rounded` = `var(--radius)`; `rounded-sm` ×0.5, `rounded-md` ×0.75, `rounded-lg` ×1, `rounded-xl` ×1.5, `rounded-2xl` ×2 |
| `font` | `--font: "<family>"` (quotes stripped from the value) | `font-sans` = `['var(--font)', 'system-ui', 'Segoe UI', 'sans-serif']` |
| `blur` | `--blur: <n>px`, `data-glass` when `> 0` | under `data-glass`, `.glass` uses `blur(var(--blur))` at 55 % surface opacity, `.glass-strong` `blur(calc(var(--blur) * 1.5))` at 90 %; otherwise both are opaque `surface` with a hairline border and a faint top-down sheen (`--sheen`) |

### 2.3 Data attributes

`applyTheme` also sets on `<html>`: `data-theme="<name>"` (for theme-specific CSS hooks),
`data-animations="true|false"`, `data-glass` (only when `blur > 0`), the `dark` class (Tailwind `darkMode: 'class'`; every theme is dark), and
updates `<meta name="theme-color">` to `colors.bg`. `animations.css` contains
`:root[data-animations="false"] *:not(.anim-spin) { animation: none; transition: none }` (spinners keep
spinning) and honours `prefers-reduced-motion` the same way.

### 2.4 Typography and layout tokens (not themeable)

`tokens.css` also defines the fluid type scale (`--fs-base: clamp(16px, 0.9375vw, 24px)`, `--fs-xs` …
`--fs-display`), layout (`--topbar-h`, `--statusbar-h`, `--gutter`, `--gap`, `--card-cover-w`), motion
(`--dur-fast/base/slow`, easings) and elevation (`--hairline`, `--hairline-hover` for the edge of a panel that is
itself a control, `--sheen`, `--shadow-float` for popovers and modals, `--shadow-lift` for a library cover that is
aimed at, `--shadow-glow` — the focus ring: 2 px of accent with a soft halo — and `--shadow-glow-inset` for rows
inside a clipping container via `.focus-ring-inset`). In Tailwind classes write `[box-shadow:var(--shadow-glow)]`:
`shadow-[var(--shadow-glow)]` is read as a shadow *colour* and renders nothing. These are design
constants, not theme fields; a theme only influences them through the colour variables they reference.

---

## 3. Background assets

`wallpaper` and `backgroundVideo` are rendered by `components/layout/Background.tsx`
(colour → wallpaper with a slow pan → `VideoBackground` → gradient veil).

With neither set (the default theme) the backdrop is the plain `bg` colour. The lock screen does not use this backdrop when the club has art:
it plays the still images of `shell.json → ads.playlist` (the attract screen's playlist) under a dark veil.

Every veil (`veil()` in `lib/look.ts`) keeps text readable over any picture: the top and bottom never go under
55 %/80 %, the theme's `--veil-floor` (§2.1) lies over the whole veil (a light theme's dark text needs a pale backing
over dark club art), and the owner's dimming of the desktop (D-105) goes no lower than `DESKTOP_MIN_DIM` (45 %),
since the desktop has headings, tabs and labels right on the picture. The lock and idle screens keep the owner's
dimming as set: their text sits on plates (`bg` at 70–90 %).

Paths are
resolved by `useResolvedAsset` (`components/media/GameArtwork.tsx`) → `assetUrl(path)` (`lib/tauri.ts`):

* Absolute `https:` / `data:` / `blob:` / `asset:` URLs pass through unchanged (the CSP allows `https:`
  for `img-src` and `media-src`).
* Relative paths are sent to `kiosk_asset_url` (`src-tauri/src/kiosk/commands.rs`), which validates
  them against the data directory (`resolve_asset`: no `..`, no absolute components, first segment must be
  `themes/…` or `cache/media/…`), checks the file exists (`notFound` otherwise) and returns the Tauri
  asset-protocol URL — on Windows `http://asset.localhost/<encodeURIComponent(full path)>`, the same
  shape as `convertFileSrc(path, "asset")`.
* `tauri.conf.json → app.security.assetProtocol.scope.allow` is `C:/ProgramData/ClubShell/themes/**`
  and `C:/ProgramData/ClubShell/cache/media/**`; anything else is refused by WebView2 even if a URL
  were forged.

Conventions: put assets under `C:\ProgramData\ClubShell\themes\assets\` and reference them as
`themes/assets/<file>` (forward slashes; backslashes are accepted and normalised). Recommended formats:
wallpaper JPEG/WebP 1920×1080 (≤ 500 KB), video H.264 MP4 1080p ≤ 30 s loop, muted, ≤ 15 MB.
`VideoBackground` renders nothing when `animations` is `false` or the tab is hidden; the wallpaper
stays.

If `CLUBSHELL_DATA_DIR` is used in development, note that the asset-protocol scope in `tauri.conf.json`
is fixed to `C:/ProgramData/ClubShell`; use `https:` URLs or copy assets there when testing videos under
`tauri dev`.

---

## 4. Built-in themes

Both ship in `config/themes/` (installed to `C:\ProgramData\ClubShell\themes\` by the Agent MSI) and are
also embedded in the frontend (`builtinThemes` in `theme/themes.ts`) and, for `default`, in the Rust
binary (`DEFAULT_THEME_JSON`). `default.json` is mandatory and always resolvable.

### 4.1 `default` — "ClubShell Obsidian"

A minimal layout with a restrained sci-fi HUD layer on top: flat obsidian panels with hairline borders, corner
brackets that lock onto the selected game and the focused element,
mono telemetry labels, dot-matrix numbers for time and money, a tick scale for the session and one ice-blue
accent. The game art carries the colour.

| Key | Hex | Role |
|-----|-----|------|
| bg | `#07090C` | obsidian background |
| surface | `#0D1117` | flat panels |
| primary | `#F4F4F5` | white actions (dark text via `--c-on-primary`) |
| accent | `#9ADFFF` | ice blue: brackets, active nav rail, the main call to action, bonuses, booked seats |
| text | `#E8F1F6` | cool near-white |
| muted | `#8B98A5` | cool grey |
| danger | `#EF4444` | red: LIVE, errors, critical timer |
| success | `#22C55E` | green |

`radius 10`, `font "Inter"`, `blur 0` (flat panels), `animations true`, no wallpaper (grid backdrop), no video.

The HUD layer is not themeable data but CSS in `tokens.css`, driven by the colour variables: `.hud-label`
(mono caps), `.num-dot` and `<DotAmount>` (Doto digits, units in the UI face), `.hud-brackets` / `.hud-focus`
(corner brackets with a faint glow), `.cut-corners` (the `cta` button; glows when aimed at), `.choice` (pick-one
controls), `.field` (the recessed well of a text field), `.cover-lift` (a cover rises when its tile is hovered or
focused), `.page-aside` (side columns start level with the main column's first block) and `.tick-scale`. The faces are
bundled (`@fontsource-variable/unbounded`, `jetbrains-mono`, `doto`), so they render offline.

### 4.2 `neon` — "Neon Night"

| Key | Hex | Role |
|-----|-----|------|
| bg | `#07060F` | near-black violet |
| surface | `#120F24` | panels |
| primary | `#A855F7` | purple actions (dark text: white would be 3.96:1) |
| accent | `#F0ABFC` | pink highlight |
| text | `#FAF5FF` | lavender-white |
| muted | `#9A92BE` | dusty violet |
| danger | `#FB7185` | rose |
| success | `#34D399` | mint |

`radius 16`, `font "Rajdhani"` (install the font on the PC or the fallback chain applies), `blur 20`,
`animations true`, wallpaper `themes/assets/neon-wallpaper.jpg`, video `themes/assets/neon-loop.mp4`.

---

## 5. Server-provided themes

The server can list themes in `GET /agents/{pcId}/config` → `AgentServerConfig.Themes`, an array of
`ThemeRef { name, url, sha256 }` (`PcInfo.cs`), and can select one through
`AgentServerConfig.Shell.Theme` (`ShellConfigOverride`). The intended flow:

1. The Agent downloads each `ThemeRef.url` (a theme JSON, optionally accompanied by asset files) into
   `themes\<name>.json`, verifying the lower-case hex `sha256`. `LocalCache`
   (`src/ClubShell.Agent/Storage/LocalCache.cs`, `GetOrDownloadAsync(url, sha256, ct)`) is the
   download/verify/atomic-rename primitive for this and for covers/ads.
2. `ShellSettingsStore.AvailableThemes` lists `themes\*.json`, so the new theme appears in
   `settings.get → availableThemes` and in the picker.
3. `ShellConfigOverride.Theme` is merged into `shell.json → theme`; the Shell reads it on the next
   `settings_get`, and the `settings.theme` store subscription reloads the theme (§6).
4. The server `refreshConfig{ themes: true }` command (`ServerCommandType.RefreshConfig`,
   `CommandReceiver.cs`) is the trigger for a re-download.

Current implementation status: the contract, the `LocalCache` primitive, the listing and the picker are in
place; `CommandReceiver` reports `themes` as refreshed but the loop that walks `ThemeRef` entries into
`themes\` is not wired yet (`CommandReceiver.cs` notes that themes have no Agent-side cache and the Shell
re-fetches them on demand). Until it lands, deploy theme files with the installer or by copying them into
`themes\` (see `ROADMAP.md`, v1.1). Files placed there manually are picked up without a restart because
`settings_list_themes` and `settings_get_theme` read the directory on every call.

---

## 6. Live switching

```
ThemePicker (screens/Pc/ShellPrefs.tsx)
  └─ useThemeStore.setTheme(name)                       store/theme.ts
       ├─ load(name) → loadTheme(name)                   theme/themes.ts
       │     └─ api.settings.getTheme(name)              Tauri: settings_get_theme → themes\<name>.json
       │        (fallback: builtinThemes[name] → DEFAULT_THEME)
       ├─ apply(theme) → applyTheme(theme)               CSS variables on <html> — visible immediately
       └─ useSettingsStore.setTheme(name)                Tauri: settings_set { theme }
             └─ Agent: settings.set → validates against AvailableThemes, persists shell.json
             └─ Rust: emits kiosk://themeChanged (payload Theme) to every window
                   ├─ main window: events.onKiosk('themeChanged') → theme.apply(p.theme)
                   ├─ overlay window: bootstrapWindow() listener → theme.apply
                   └─ ads windows: same
```

* `setTheme` applies first and persists second; if persisting fails the theme stays applied, the error is
  re-thrown, and `ThemePicker` shows it and reloads the previous theme.
* `store/index.ts` also subscribes to `settings.theme`: when the value changes from elsewhere (server
  override, `sys_set_locale`-style pushes, another window) and differs from `theme.name`, it calls
  `theme.load(name)`. This is what makes a server-selected theme take effect without user action.
* `kiosk://themeChanged` carries the full `Theme` object, so the secondary windows never read the file
  themselves.
* Everything is CSS-variable driven; there is no re-mount, no flash, and running animations continue.

---

## 6.1 The club's own accent and wallpaper

A club owner does not need a theme file to make the screen theirs. In the admin console (**Экран игрока**) they set a
name, an accent colour, a logo, a wallpaper, banners and rules; the server sends them as `shell.club` and the Agent
exposes them as `ShellSettings.club`. `setAccentOverride()` (`src/theme/themes.ts`) puts the club accent over whichever
theme is active, including after a live theme switch; `Background` prefers the club wallpaper over `theme.wallpaper`
(a game's own hero still wins on its details screen). Empty fields keep the theme's values.

## 7. Creating a custom theme

1. Copy `config/themes/default.json` to `C:\ProgramData\ClubShell\themes\<name>.json`. `<name>` is
   lower-case ASCII, no spaces or dots (e.g. `arena-red`).
2. Set `"name": "<name>"` (identical to the file name) and a `displayName`.
3. Pick the eight colours. Start from `bg` and `surface` (surface should be 4–8 % lighter than bg so
   panels separate from the page — at 55 % opacity too, if the theme sets `blur`), then `text`/`muted`, then `primary`/`accent`, then the
   semantic `danger`/`success`.
4. Choose `radius` (8–20 px reads well at 1080p), `blur` (0 = flat panels; keep 0 on weak GPUs), `font` (must be installed on
   the PC; `Inter` and `Segoe UI` are safe), `animations`.
5. Drop `wallpaper` / `backgroundVideo` files into `themes\assets\` and reference them as
   `themes/assets/<file>`, or leave `null`.
6. Validate the JSON (`python -m json.tool <name>.json`). Open the Shell settings → *Theme*: the new
   entry appears in the picker; select it. Check the logs for `theme name does not match its file name` or
   `theme file invalid; using embedded default`.
7. To make it the default for the PC set `"theme": "<name>"` in `shell.json` (or via the server
   override). To ship it with the installer add it to `installer/wix/Components.wxs` next to
   `default.json` / `neon.json`.

Kiosk-specific advice: players sit 60–80 cm from a 24–27" panel under club lighting; avoid pure `#000`
backgrounds (OLED smear, banding on cheap panels) and very saturated `text` colours.

### 7.1 Contrast and accessibility

The theme author owns `text`, `muted`, `bg` and `surface`; the coloured keys are kept readable by `themePalette`
(§2.1). The bundled themes, as `colors.test.ts` holds them:

| Pair | Minimum (WCAG 2.2) | Obsidian | Daylight | Neon |
|------|--------------------|----------|----------|------|
| `text` on `bg` | 4.5:1 (AA body text) | 17.4:1 | 15.9:1 | 18.8:1 |
| `text` on `surface` | 4.5:1 | 16.5:1 | 17.9:1 | 17.5:1 |
| `muted` on `surface` | 6:1 (it also sits on tints and glass) | 7.6:1 | 7.8:1 | 6.5:1 |
| `on-primary` on `primary` (buttons) | 4.5:1 | 18.1:1 | 17.9:1 | 5.1:1 |
| `on-accent` on `accent` | 4.5:1 | 13.6:1 | 5.9:1 | 11.5:1 |
| `accent` on `surface` (focus ring, active tab) | 3:1 (non-text) | 13.0:1 | 5.9:1 | 10.7:1 |
| `*-ink` on `bg`, `surface` and its 20 % tint (worst key) | 4.5:1 | 4.7:1 | 5.1:1 | 4.7:1 |
| `.field` edge on the panel | 3:1 (non-text) | 3.0:1 | 3.0:1 | 3.0:1 |

`e2e: contrast.spec.ts` measures every text on the lock screen, the desktop, the wallet, the bar and the HUD in all three
themes (with and without the club's picture and accent) against the pixels under it, so a colour, an opacity or a veil
that slips under AA fails the run. Keep
`primary` and `danger` distinguishable for red–green colour blindness (the UI also uses icons and text,
never colour alone, but the session timer is red-coded). The focus ring is `--shadow-glow` built from
`accent`, which `themePalette` keeps at 3:1 on `bg` and `surface`, since gamepad/keyboard users navigate by it.
`animations: false` is the reduced-motion switch; `blur: 0` improves legibility on low-contrast panels.

---

## 8. Localising theme names

`displayName` is a single string and is rendered as-is by `ThemeSwatch` (`Settings.tsx`), so pick a name
that works in Russian, Uzbek and English (brand names, "Neon", "Arena") rather than a sentence. The i18n
bundles carry `settings.themeDefault` ("ClubShell Default") and `settings.themeNeon` ("Neon Night") for the
two built-ins; they are currently unused by the picker and exist so a future picker can prefer
`t('settings.theme<Pascal name>')` when the key exists and fall back to `displayName`. If you add a custom
theme and want translated names today, add `settings.theme<Name>` keys to
`C:\ProgramData\ClubShell\locales\<locale>.json` (the `kiosk_i18n_bundle` override mechanism, see
`TAURI_SHELL.md` §2.5) so the strings are ready when the picker consumes them.
