/**
 * The PC's graphics cards by vendor: which one games run on, its short name for the top bar, and which vendor panel
 * the "Видеокарта" card offers — the vendor of the PC's GPU (`sys_hardware`) matched against what `pc_gpu_panels`
 * knows of each vendor's panel. Pure, so it is unit-tested without a browser.
 */
import type { GpuPanelInfo, GpuVendor } from '@/lib/tauri';

/** When a PC has several adapters the first vendor here wins: discrete cards before an Intel iGPU next to them. */
export const GPU_VENDOR_PRIORITY: readonly GpuVendor[] = ['nvidia', 'amd', 'intel'];

const VENDOR_PATTERNS: Record<GpuVendor, RegExp> = {
  nvidia: /\b(nvidia|geforce|quadro|tesla)\b|\b[gr]tx\s?\d/i,
  amd: /\b(amd|radeon|ati)\b/i,
  intel: /\bintel\b|\b(arc|iris)\b|\b(uhd|hd) graphics\b/i,
};

/** Vendor of a GPU model string (`NVIDIA GeForce RTX 4070`); `null` for virtual / unknown adapters. */
export function gpuVendorOf(model: string): GpuVendor | null {
  return GPU_VENDOR_PRIORITY.find((vendor) => VENDOR_PATTERNS[vendor].test(model)) ?? null;
}

/** The card games run on: a discrete NVIDIA / AMD card before the Intel iGPU next to it, else the first adapter. */
export function primaryGpu<T extends { model: string }>(gpus: readonly T[]): T | null {
  for (const vendor of GPU_VENDOR_PRIORITY) {
    const gpu = gpus.find((g) => gpuVendorOf(g.model) === vendor);
    if (gpu) {
      return gpu;
    }
  }
  return gpus[0] ?? null;
}

/** The model number players know a card by (`RTX 4070`, `RX 7800 XT`, `GTX 1660 SUPER`, `Arc A770`). */
const MODEL_RE = /\b(?:[GR]TX|RX|GT|MX)\s?[A-Z]?\d{3,4}[A-Z]?(?:\s(?:Ti|SUPER|XTX|XT|GRE))*\b|\bArc\s[AB]\d{3}\b/i;

/**
 * `NVIDIA GeForce RTX 4070` → `RTX 4070`, `AMD Radeon RX 7800 XT` → `RX 7800 XT`; a name without a model number only
 * loses its vendor and trademarks (`Intel(R) UHD Graphics 770` → `UHD Graphics 770`).
 */
export function gpuShortName(model: string): string {
  const clean = model
    .replace(/\((R|TM|C)\)/gi, '')
    .replace(/\s+/g, ' ')
    .trim();
  const hit = MODEL_RE.exec(clean);
  if (hit) {
    return hit[0];
  }
  return (
    clean
      .replace(/^(NVIDIA|AMD|ATI|Intel)\s+/i, '')
      .replace(/\s+Series$/i, '')
      .trim() || clean
  );
}

/** The panel to offer, with the GPU model it belongs to. */
export interface GpuPanelChoice {
  vendor: GpuVendor;
  panel: GpuPanelInfo;
  /** `null` when the hardware list was unavailable and the panel was picked from what is installed. */
  model: string | null;
}

/** Product names of the panels, as `pc_gpu_panels` gives them. */
export const GPU_PANEL_NAMES: Readonly<Record<GpuVendor, string>> = {
  nvidia: 'NVIDIA Control Panel',
  amd: 'AMD Software',
  intel: 'Intel Graphics Command Center',
};

/** `vendor`'s entry of `panels`, or — when `pc_gpu_panels` did not list it (it failed) — nothing known of it. */
export function panelOf(vendor: GpuVendor, panels: readonly GpuPanelInfo[]): GpuPanelInfo {
  return (
    panels.find((p) => p.vendor === vendor) ?? {
      vendor,
      name: GPU_PANEL_NAMES[vendor],
      installed: false,
      found: null,
      players: null,
      blocked: null,
    }
  );
}

/**
 * Whether the player gets the button for a card of `panel.vendor` (the club's `features.gpuPanel` is checked by the
 * caller): NVIDIA's always — installed or not, a click on a panel that cannot open says why, so a failed install check
 * never hides it; AMD's and Intel's only when the Agent lets players open them (the owner's second switch: their settings
 * are not rolled back at boot).
 */
export function gpuPanelOffered(panel: GpuPanelInfo): boolean {
  return panel.vendor === 'nvidia' || panel.players === true;
}

/**
 * The panel for the best card of `models` that gets a button (`gpuPanelOffered`), whether it is installed or not.
 * Without a hardware list (`models === null`: the Agent is offline) the first installed one is offered; with one, a
 * panel for a card the PC does not have never is.
 */
export function pickGpuPanel(models: readonly string[] | null, panels: readonly GpuPanelInfo[]): GpuPanelChoice | null {
  for (const vendor of GPU_VENDOR_PRIORITY) {
    const panel = panelOf(vendor, panels);
    if (!gpuPanelOffered(panel)) {
      continue;
    }
    if (models === null) {
      if (panel.installed) {
        return { vendor, panel, model: null };
      }
      continue;
    }
    const model = models.find((m) => gpuVendorOf(m) === vendor);
    if (model !== undefined) {
      return { vendor, panel, model };
    }
  }
  return null;
}

/** One line for the Shell log: why the «Видеокарта» card is shown or not. */
export function describeGpuChoice(
  enabled: boolean,
  models: readonly string[] | null,
  panels: readonly GpuPanelInfo[] | null,
  choice: GpuPanelChoice | null,
): string {
  const list =
    panels === null
      ? 'not asked'
      : panels
          .map(
            (p) =>
              `${p.vendor} installed=${String(p.installed)} found=${p.found ?? '-'} players=${String(p.players)} blocked=${p.blocked ?? '-'}`,
          )
          .join('; ') || 'none';
  const verdict = choice
    ? `shown: ${choice.vendor}${choice.panel.blocked ? ` (a click will say ${choice.panel.blocked})` : ''}`
    : !enabled
      ? 'hidden: features.gpuPanel is off'
      : models !== null && !models.some((m) => gpuVendorOf(m) !== null)
        ? 'hidden: no NVIDIA, AMD or Intel card in the hardware list'
        : "hidden: no panel offered for this card (AMD/Intel need the owner's switch)";
  return `graphics panel card ${verdict}; features.gpuPanel=${String(enabled)}; cards=${models === null ? 'unknown' : JSON.stringify(models)}; panels: ${list}`;
}
