/** The kiosk's Alt+Tab list as Rust sends it (`kiosk://overlay { kind: "switcher", payload }`, D-113). */

export interface SwitcherItem {
  title: string;
  icon: string | null;
  /** The Shell's own window ("home"); its title is the overlay's to name. */
  shell: boolean;
}

export interface SwitcherModel {
  items: SwitcherItem[];
  selected: number;
}

function asRecord(value: unknown): Record<string, unknown> {
  return typeof value === 'object' && value !== null ? (value as Record<string, unknown>) : {};
}

/** `{ items: [{ title, icon, shell }], selected }`; anything malformed reads as an empty list, the selection is clamped. */
export function switcherModel(payload: unknown): SwitcherModel {
  const p = asRecord(payload);
  const raw = Array.isArray(p['items']) ? p['items'] : [];
  const items: SwitcherItem[] = raw.map((entry) => {
    const e = asRecord(entry);
    const icon = e['icon'];
    return {
      title: typeof e['title'] === 'string' ? e['title'] : '',
      icon: typeof icon === 'string' && icon.startsWith('data:image/') ? icon : null,
      shell: e['shell'] === true,
    };
  });
  const sel = p['selected'];
  const selected = typeof sel === 'number' && Number.isInteger(sel) ? sel : 0;
  return { items, selected: items.length > 0 ? Math.min(Math.max(selected, 0), items.length - 1) : 0 };
}
