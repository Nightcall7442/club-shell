/**
 * "Видеокарта": one button that opens the graphics-card vendor's own panel (NVIDIA Control Panel, AMD Software, Intel
 * Graphics Command Center) over the shell (`pc_gpu_panel_open`). The kiosk guard steps aside while the panel is open
 * and the shell comes back on top when it closes. Shown whenever the club allows it (`features.gpuPanel`, on by default
 * since D-127) and the PC has an NVIDIA card (`sys_hardware`) — AMD's and Intel's only when the Agent lets players open
 * them (the owner's second switch, their settings are not rolled back). It is never hidden because an install check
 * failed: a click on a panel that cannot open says why (not installed, not allowed by the club, no session, Windows'
 * error). NVIDIA's settings come back to the PC's baseline at the next boot (D-127).
 */
import type { TFunction } from 'i18next';
import { useEffect, useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { SettingsSection } from '@/components/settings/SettingsSection';
import { Button } from '@/components/ui/Button';
import { log } from '@/lib/logger';
import { api, toShellApiError, type GpuPanelInfo, type GpuVendor } from '@/lib/tauri';
import { useSettingsStore } from '@/store';
import { describeGpuChoice, pickGpuPanel, type GpuPanelChoice } from './gpuVendor';
import { ExternalIcon, GpuIcon } from './icons';

/** The last decision logged: the Shell log gets it once, and again only when it changes. */
let lastLogged: string | null = null;

function logChoice(line: string): void {
  if (line !== lastLogged) {
    lastLogged = line;
    log.info(line);
  }
}

/**
 * The panel to offer (`null`: none, or not known yet — see `ready`). The GPU list is the store's `sys_hardware`;
 * `pc_gpu_panels` is only asked while `enabled` (the club's `features.gpuPanel`); when it fails the card still shows for
 * an NVIDIA GPU. Why the card is shown or hidden goes to the Shell log at INFO.
 */
export function useGpuPanelChoice(enabled: boolean): { choice: GpuPanelChoice | null; ready: boolean } {
  const hardware = useSettingsStore((s) => s.hardware);
  const hardwareFailed = useSettingsStore((s) => s.hardwareStatus === 'error');
  const [panels, setPanels] = useState<GpuPanelInfo[] | null>(null);

  useEffect(() => {
    if (!enabled) {
      return undefined;
    }
    let active = true;
    api.pc.gpuPanels().then(
      (list) => active && setPanels(list),
      (e: unknown) => {
        log.warn('pc_gpu_panels failed; the card goes by the hardware list', toShellApiError(e).toJSON());
        if (active) {
          setPanels([]);
        }
      },
    );
    return () => {
      active = false;
    };
  }, [enabled]);

  const models = useMemo(() => (hardware ? hardware.gpu.map((g) => g.model) : null), [hardware]);

  const result = useMemo(() => {
    if (!enabled) {
      return { choice: null, ready: true };
    }
    // Wait for the hardware list; when it failed (Agent offline), `pickGpuPanel` offers the first installed panel.
    if (panels === null || (hardware === null && !hardwareFailed)) {
      return { choice: null, ready: false };
    }
    return { choice: pickGpuPanel(models, panels), ready: true };
  }, [enabled, panels, hardware, hardwareFailed, models]);

  useEffect(() => {
    if (result.ready) {
      logChoice(describeGpuChoice(enabled, models, enabled ? panels : null, result.choice));
    }
  }, [result, enabled, models, panels]);

  return result;
}

/** What to tell the player when `pc_gpu_panel_open` failed: the precise reason when it is a known one. */
export function gpuOpenErrorText(error: unknown, vendor: GpuVendor, t: TFunction): string {
  const shell = toShellApiError(error);
  const details = (shell.details ?? {}) as { reason?: unknown; rule?: unknown; error?: unknown };
  const reason = typeof details.reason === 'string' ? details.reason : null;
  const rule = typeof details.rule === 'string' ? details.rule : null;
  if (reason === 'notInstalled') {
    return t(`admin.gpuNotInstalled.${vendor}`);
  }
  if (reason === 'noSession') {
    return t('pcSettings.gpuError.noSession');
  }
  if (rule === 'features.gpuPanel' || reason === 'notAllowed') {
    return t('pcSettings.gpuError.notAllowed');
  }
  if (rule === 'games.gpuPanel.otherVendorsForPlayers' || reason === 'otherVendors') {
    return t('pcSettings.gpuError.otherVendors');
  }
  if (reason === 'noGpu') {
    return t('pcSettings.gpuError.noGpu');
  }
  if (reason === 'launchFailed') {
    return t('pcSettings.gpuError.launchFailed', {
      error: typeof details.error === 'string' ? details.error : shell.message,
    });
  }
  return `${t('pcSettings.gpuError.failed')} (${shell.code}: ${shell.message})`;
}

export interface GpuPanelSectionProps {
  choice: GpuPanelChoice;
  className?: string;
}

export function GpuPanelSection({ choice, className }: GpuPanelSectionProps): JSX.Element {
  const { t } = useTranslation();
  const [opening, setOpening] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const open = async (): Promise<void> => {
    setOpening(true);
    setError(null);
    try {
      await api.pc.openGpuPanel(choice.vendor);
    } catch (e) {
      log.warn(`graphics panel ${choice.vendor} did not open`, toShellApiError(e).toJSON());
      setError(gpuOpenErrorText(e, choice.vendor, t));
    } finally {
      setOpening(false);
    }
  };

  return (
    <SettingsSection title={t('pcSettings.gpu')} description={t('pcSettings.gpuHint')} className={className}>
      <div className="flex items-center gap-4">
        <span
          aria-hidden="true"
          className="grid h-14 w-14 shrink-0 place-items-center rounded-lg bg-accent/10 text-accent [&>svg]:h-8 [&>svg]:w-8"
        >
          <GpuIcon />
        </span>
        <div className="min-w-0" translate="no">
          <span className="block truncate text-lg font-semibold">
            {choice.model ?? t(`pcSettings.vendor.${choice.vendor}`)}
          </span>
          <span className="block truncate text-sm text-muted">{choice.panel.name}</span>
        </div>
      </div>
      {choice.vendor === 'nvidia' && (
        // D-127: NVIDIA's settings come back to the club's baseline at the next boot.
        <p className="text-sm text-muted" data-testid="gpu-rollback-hint">
          {t('pcSettings.gpuRollback')}
        </p>
      )}
      {error && (
        <p role="alert" className="text-sm text-danger" data-testid="gpu-error">
          {error}
        </p>
      )}
      <Button size="lg" block className="mt-auto" loading={opening} icon={<ExternalIcon />} onClick={() => void open()}>
        {t('pcSettings.gpuOpen', { name: choice.panel.name })}
      </Button>
    </SettingsSection>
  );
}
