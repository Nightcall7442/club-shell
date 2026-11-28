/**
 * The kiosk's own Alt+Tab list (D-113) on the native overlay window (`kiosk://overlay { kind: "switcher" }`). Rust
 * owns the keys and the switching: while Alt is held it sends the Shell ("home") and the player's programs with the
 * selected one, and hides the overlay when Alt is released (the selected window goes to the front) or on Esc. The
 * overlay is click-through and never takes the focus: this is a picture, not a control.
 */
import clsx from 'clsx';
import { useTranslation } from 'react-i18next';
import { switcherModel, type SwitcherItem } from '@/lib/switcher';

function HomeIcon(): JSX.Element {
  return (
    <svg
      aria-hidden="true"
      viewBox="0 0 24 24"
      className="h-12 w-12 text-primary"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.8"
      strokeLinecap="round"
      strokeLinejoin="round"
    >
      <path d="M3 10.5 12 3l9 7.5" />
      <path d="M5 9.5V21h14V9.5" />
      <path d="M10 21v-6h4v6" />
    </svg>
  );
}

function ProgramIcon({ item }: { item: SwitcherItem }): JSX.Element {
  if (item.icon) {
    return <img src={item.icon} alt="" className="h-12 w-12 object-contain" draggable={false} />;
  }
  return (
    <span
      aria-hidden="true"
      className="flex h-12 w-12 items-center justify-center rounded-xl bg-text/10 text-[length:var(--fs-xl)] font-bold text-text"
    >
      {item.title.trim().charAt(0).toUpperCase() || '?'}
    </span>
  );
}

export function SwitcherOverlay({ payload }: { payload: unknown }): JSX.Element | null {
  const { t } = useTranslation();
  const model = switcherModel(payload);
  if (model.items.length === 0) {
    return null;
  }
  const current = model.items[model.selected];
  const currentTitle = current?.shell ? t('kiosk.switcherHome') : (current?.title ?? '');
  return (
    <div className="pointer-events-none fixed inset-0 flex items-center justify-center px-[var(--gutter)]">
      <div
        role="listbox"
        aria-label={t('kiosk.switcherTitle')}
        className="glass-strong flex max-w-[90vw] flex-col items-center gap-4 rounded-[calc(var(--radius)*2)] px-8 py-6"
        style={{ boxShadow: '0 30px 80px -24px rgb(0 0 0 / 0.9)' }}
      >
        <ul className="flex max-w-full flex-wrap justify-center gap-3">
          {model.items.map((item, i) => {
            const label = item.shell ? t('kiosk.switcherHome') : item.title;
            const selected = i === model.selected;
            return (
              <li
                key={`${i}-${label}`}
                role="option"
                aria-selected={selected}
                aria-label={label}
                className={clsx(
                  'flex w-28 flex-col items-center gap-2 rounded-xl border-2 p-3',
                  selected ? 'border-primary bg-primary/15' : 'border-transparent',
                )}
              >
                {item.shell ? <HomeIcon /> : <ProgramIcon item={item} />}
                <span className="line-clamp-2 w-full break-words text-center text-xs font-medium text-muted">
                  {label}
                </span>
              </li>
            );
          })}
        </ul>
        <p className="max-w-[40rem] truncate text-[length:var(--fs-lg)] font-semibold text-text">{currentTitle}</p>
        <p className="text-xs text-muted">{t('kiosk.switcherHint')}</p>
      </div>
    </div>
  );
}
