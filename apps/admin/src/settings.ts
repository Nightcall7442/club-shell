/**
 * Shared state of the club settings document for the owner's pages: load once, edit a draft, save the changed keys.
 * `useClubSettings()` returns the draft, a setter per key, `dirty`, `save()` and `reset()`.
 */
import { useCallback, useEffect, useState } from 'react';
import { clubApi, type ClubSettings } from '@/api';
import { describe } from '@/errors';

/** Fired on `window` after the owner saves club settings, so the console shell reloads what it shows. */
export const SETTINGS_SAVED = 'clubshell:settings-saved';
export interface ClubSettingsState {
  data: ClubSettings | null;
  draft: ClubSettings | null;
  error: string | null;
  dirty: boolean;
  saving: boolean;
  /** `value`: the key's new value, or a function of the draft's current one (a change that lands after a wait). */
  set: <K extends keyof ClubSettings>(
    key: K,
    value: ClubSettings[K] | ((current: ClubSettings[K]) => ClubSettings[K]),
  ) => void;
  save: () => Promise<boolean>;
  reset: () => void;
  reload: () => Promise<void>;
  /**
   * Saves one key at once, outside the draft and the save bar (the promo codes: each code is saved by its own dialog).
   * `update` gets the key as the server has it now (read fresh, so another console's change is not overwritten) and
   * returns the value to save; the saved value then replaces the key in both the loaded copy and the draft, leaving the
   * draft's other unsaved changes as they are. Throws what the server refused, for the caller to show.
   */
  commit: <K extends keyof ClubSettings>(
    key: K,
    update: (current: ClubSettings[K]) => ClubSettings[K],
  ) => Promise<void>;
}

export function useClubSettings(): ClubSettingsState {
  const [data, setData] = useState<ClubSettings | null>(null);
  const [draft, setDraft] = useState<ClubSettings | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);

  const reload = useCallback(async () => {
    try {
      const s = await clubApi.settings();
      setData(s);
      setDraft(s);
      setError(null);
    } catch (e) {
      setError(describe(e));
    }
  }, []);

  useEffect(() => {
    void reload();
  }, [reload]);

  const set = useCallback<ClubSettingsState['set']>((key, value) => {
    setDraft((d) => (d ? { ...d, [key]: typeof value === 'function' ? value(d[key]) : value } : d));
  }, []);

  const changed = (): Partial<ClubSettings> => {
    if (!data || !draft) return {};
    const out: Partial<ClubSettings> = {};
    for (const k of Object.keys(draft) as (keyof ClubSettings)[]) {
      if (JSON.stringify(draft[k]) !== JSON.stringify(data[k])) (out as Record<string, unknown>)[k] = draft[k];
    }
    return out;
  };

  const save = async (): Promise<boolean> => {
    const diff = changed();
    if (Object.keys(diff).length === 0) return true;
    setSaving(true);
    try {
      await clubApi.saveSettings(diff);
      await reload();
      // The rail, the wallpaper and the receipts show the new name and logo at once, not on the next poll.
      window.dispatchEvent(new Event(SETTINGS_SAVED));
      return true;
    } catch (e) {
      setError(describe(e));
      return false;
    } finally {
      setSaving(false);
    }
  };

  const commit = useCallback(
    async <K extends keyof ClubSettings>(key: K, update: (current: ClubSettings[K]) => ClubSettings[K]) => {
      const before = await clubApi.settings();
      await clubApi.saveSettings({ [key]: update(before[key]) } as Partial<ClubSettings>);
      const after = await clubApi.settings();
      const take = (d: ClubSettings | null): ClubSettings => (d ? { ...d, [key]: after[key] } : after);
      setData(take);
      setDraft(take);
    },
    [],
  );

  return {
    data,
    draft,
    error,
    dirty: Object.keys(changed()).length > 0,
    saving,
    set,
    save,
    reset: () => setDraft(data),
    reload,
    commit,
  };
}
