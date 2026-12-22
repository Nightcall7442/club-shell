/**
 * Cashier control (owner only): the signals the server finds in the staff journal — cash short at close, sessions
 * refunded minutes after opening, big discounts handed out, the same client topped up again and again, money taken
 * with no shift open — per cashier for 7 / 30 / 90 days, the journal itself, and the thresholds of the rules. Desk
 * top-ups taken back (D-91) are listed apart («Отмены пополнений»): the server keeps them out of the contract's journal.
 */
import { useEffect, useState } from 'react';
import clsx from 'clsx';
import {
  clubApi,
  type AuditAction,
  type AuditEntry,
  type ControlFlag,
  type ControlReport,
  type ControlSettings,
  type Severity,
} from '@/api';
import { describe } from '@/errors';
import { dateLocale, t } from '@/i18n';
import { money } from '@/format';
import { CheckIcon } from '@/icons';
import { REASON_LABEL, TOPUP_CANCEL_REASON_LABEL } from '@/labels';
import { methodName } from '@/paybox';
import { useClubSettings } from '@/settings';
import { Badge, Button, Field, MoneyInput, Note, NumberInput, PageHeader, SaveBar, Section, Sum, Table } from '@/ui';
import { OwnerPage, PeriodChips } from './ownerKit';

const uzs = (minor: number): string => money({ amount: minor, currency: 'UZS' });

const ACTION_LABEL: Record<AuditAction, string> = {
  shiftOpen: 'Открытие смены',
  shiftClose: 'Закрытие смены',
  topUp: 'Пополнение',
  sessionOpen: 'Открыл время',
  sessionExtend: 'Продлил время',
  sessionEnd: 'Завершил сеанс',
  promoRedeem: 'Промокод',
  clientGroup: 'Группа клиента',
  blacklist: 'Чёрный список',
  stockReceive: 'Приход товара',
  stockEdit: 'Правка остатка',
  pcCommand: 'Команда ПК',
  clientPassword: 'Пароль клиента',
  clientCard: 'Карта клиента',
  // Outside the contract's enum for now (D-44): the server does not list them here yet, the labels are ready.
  cashIn: 'Внесение',
  cashOut: 'Изъятие',
  payout: 'Выдача гостю',
  topUpCancel: 'Отмена пополнения',
  clientBirthDate: 'Дата рождения',
};

/** `YYYY-MM-DD` → `ДД.ММ.ГГГГ`; anything else — «—». */
function dmy(v: unknown): string {
  return typeof v === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(v) ? v.split('-').reverse().join('.') : '—';
}

/**
 * A signal is something for the owner to look into, so it is amber (F keeps red for a refusal, a blocked PC and ending
 * a session): serious glows, worth attention is a plain amber dot, for info is muted.
 */
const SEVERITY_DOT: Record<Severity, string> = {
  high: 'bg-warning shadow-[0_0_0_3px_rgb(var(--c-warning)/0.14),0_0_10px_rgb(var(--c-warning)/0.5)]',
  medium: 'bg-warning/60',
  low: 'bg-muted',
};

const SEVERITY_LABEL: Record<Severity, string> = {
  high: 'Серьёзно',
  medium: 'Внимание',
  low: 'Для сведения',
};

/** Actions that move money: done with no shift open they are a signal of their own. */
const MONEY: ReadonlySet<AuditAction> = new Set([
  'topUp',
  'sessionOpen',
  'sessionExtend',
  'sessionEnd',
  'promoRedeem',
  'cashIn',
  'cashOut',
  'payout',
]);

function dateTime(iso: string): string {
  return new Date(iso).toLocaleString(dateLocale(), {
    day: '2-digit',
    month: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
  });
}

/** The flag in the console language; the server sends the facts, not the sentence. */
function flagText(f: ControlFlag): string {
  const p = f.params;
  const detail = p['detail'] ? ` · ${p['detail']}` : '';
  switch (f.kind) {
    case 'shortfall':
      return t('Недостача в кассе при закрытии смены: {sum}', { sum: uzs(Number(p['short'] ?? f.amount)) });
    case 'earlyEnds':
      return t('{count} сеанса за смену закрыты с возвратом вскоре после открытия', { count: p['count'] ?? 0 });
    case 'earlyEnd':
      return t('Сеанс закрыт через {min} мин с возвратом', { min: p['minutes'] ?? 0 }) + detail;
    case 'discount':
      return (
        t('Клиент переведён в группу «{group}» со скидкой {pct}%', { group: p['group'] ?? '', pct: p['pct'] ?? 0 }) +
        detail
      );
    case 'sameClient':
      return t('{count} пополнения одному клиенту за смену', { count: p['count'] ?? 0 }) + detail;
    case 'noShift':
      return (
        t('Операция без открытой смены: {action}', { action: t(ACTION_LABEL[p['action'] as AuditAction] ?? '') }) +
        detail
      );
    case 'bigCash':
      return t('Крупное пополнение наличными') + detail;
    default:
      return f.kind;
  }
}

/** A top-up taken back (D-91): whose, by which method, why, and the right amount when it was corrected in the same step. */
function correctionDetail(e: AuditEntry): string {
  const text = (k: string): string => (typeof e.meta[k] === 'string' ? (e.meta[k] as string) : '');
  const reason = text('reasonCode');
  const to = typeof e.meta['correctedTo'] === 'number' ? (e.meta['correctedTo'] as number) : null;
  return [
    e.detail,
    text('method') ? methodName(text('method')) : '',
    reason ? t(TOPUP_CANCEL_REASON_LABEL[reason as keyof typeof TOPUP_CANCEL_REASON_LABEL] ?? reason) : '',
    text('note'),
    to !== null ? t('исправлено на {sum}', { sum: uzs(to) }) : '',
  ]
    .filter(Boolean)
    .join(' · ');
}

/** What the journal row says after the action; shift rows spell out the cash, the rest show the server's detail. */
function journalDetail(e: AuditEntry): string {
  if (e.action === 'shiftClose') {
    return t('ожидалось {expected} · посчитано {counted}', {
      expected: uzs(Number(e.meta['expected'] ?? 0)),
      counted: uzs(Number(e.meta['counted'] ?? 0)),
    });
  }
  if (e.action === 'shiftOpen') return t('наличные на начало');
  // A cash move names its reason by code (the server stores no localized text) and the cashier's note.
  if (e.action === 'cashIn' || e.action === 'cashOut') {
    const code = typeof e.meta['reasonCode'] === 'string' ? e.meta['reasonCode'] : '';
    const note = typeof e.meta['note'] === 'string' ? e.meta['note'] : '';
    return [code ? t(REASON_LABEL[code] ?? code) : '', note].filter(Boolean).join(' · ');
  }
  if (e.action === 'payout') return t('наличными · {name}', { name: e.detail });
  return e.detail;
}

function Dot({ severity }: { severity: Severity }): JSX.Element {
  return (
    <span
      aria-hidden="true"
      className={clsx('inline-block h-[7px] w-[7px] shrink-0 rounded-full', SEVERITY_DOT[severity])}
    />
  );
}

function FlagCounts({ flags }: { flags: Record<Severity, number> }): JSX.Element {
  const total = flags.high + flags.medium + flags.low;
  if (total === 0)
    return (
      <span className="inline-flex items-center gap-1.5 font-sans text-[13px] text-dim">
        <CheckIcon size={14} strokeWidth={2} className="text-accent" />
        {t('Чисто')}
      </span>
    );
  return (
    <span className="flex items-center justify-end gap-3">
      {(['high', 'medium', 'low'] as const).map((s) =>
        flags[s] > 0 ? (
          <span key={s} className="flex items-center gap-1.5" title={t(SEVERITY_LABEL[s])}>
            <Dot severity={s} />
            <span className="tnum">{flags[s]}</span>
          </span>
        ) : null,
      )}
    </span>
  );
}

function Thresholds(): JSX.Element | null {
  const st = useClubSettings();
  const c = st.draft?.control;
  const error = st.error && <Note tone="err">{st.error}</Note>;
  if (!c) return error || null;
  const set = (patch: Partial<ControlSettings>): void => st.set('control', { ...c, ...patch });
  return (
    <>
      <Section title={t('Пороги')}>
        <div className="grid grid-cols-1 gap-x-5 gap-y-4 md:grid-cols-2 xl:grid-cols-3">
          <Field label={t('Раннее закрытие — в первые, мин')}>
            <NumberInput value={c.earlyEndMinutes} min={1} max={120} onChange={(v) => set({ earlyEndMinutes: v })} />
          </Field>
          <Field label={t('Ранних закрытий за смену — тревога от')}>
            <NumberInput value={c.earlyEndsPerShift} min={1} max={50} onChange={(v) => set({ earlyEndsPerShift: v })} />
          </Field>
          <Field label={t('Скидка группы — отмечать от, %')}>
            <NumberInput value={c.discountPct} min={1} max={100} onChange={(v) => set({ discountPct: v })} />
          </Field>
          <Field label={t('Пополнений одному клиенту за смену — от')}>
            <NumberInput value={c.sameClientTopups} min={2} max={50} onChange={(v) => set({ sameClientTopups: v })} />
          </Field>
          <Field label={t('Недостача в кассе — тревога от')}>
            <MoneyInput compact value={c.shortfallFrom} onChange={(v) => set({ shortfallFrom: v })} />
          </Field>
        </div>
        <p className="text-[12.5px] text-dim">
          {t('Серьёзные сигналы сразу уходят на вебхуки, подписанные на событие suspicious.')}
        </p>
      </Section>
      {error}
      <SaveBar
        dirty={st.dirty}
        saving={st.saving}
        onSave={() => void st.save()}
        onReset={st.reset}
        label={t('Есть несохранённые изменения')}
      />
    </>
  );
}

export default function ControlPage(): JSX.Element {
  const [days, setDays] = useState<number>(7);
  const [staffId, setStaffId] = useState<string | null>(null);
  const [data, setData] = useState<ControlReport | null>(null);
  const [note, setNote] = useState<{ text: string; tone: 'ok' | 'err' } | null>(null);

  useEffect(() => {
    let alive = true;
    clubApi
      .control(days, staffId)
      .then((r) => {
        if (!alive) return;
        setData(r);
        setNote(null);
      })
      .catch((e: unknown) => alive && setNote({ text: describe(e), tone: 'err' }));
    return () => {
      alive = false;
    };
  }, [days, staffId]);

  const who = staffId ? data?.staff.find((s) => s.staffId === staffId)?.staffName : null;

  return (
    <OwnerPage>
      <PageHeader
        title={t('Контроль кассиров')}
        caption={t('Бизнес')}
        actions={<PeriodChips value={days} onChange={setDays} />}
      />
      <Note note={note} />

      {data && (
        <>
          <Section title={t('Кассиры')} bodyClassName="p-2">
            <Table
              rows={data.staff}
              rowKey={(s) => s.staffId}
              selectedKey={staffId}
              onRowClick={(s) => setStaffId(s.staffId === staffId ? null : s.staffId)}
              empty={t('За период действий не было')}
              columns={[
                {
                  key: 'who',
                  title: t('Сотрудник'),
                  render: (s) => <span className="font-medium text-hi">{s.staffName}</span>,
                },
                { key: 'ops', title: t('Операций'), num: true, render: (s) => s.operations },
                { key: 'topups', title: t('Пополнения'), num: true, render: (s) => <Sum minor={s.topUps} /> },
                { key: 'refunds', title: t('Возвраты'), num: true, render: (s) => <Sum minor={s.refunds} /> },
                {
                  key: 'cancels',
                  title: t('Отмены пополнений'),
                  num: true,
                  render: (s) =>
                    (s.topUpCancels ?? 0) > 0 ? (
                      <span className="font-semibold text-warning">
                        {s.topUpCancels} · <Sum minor={s.topUpCancelled ?? 0} />
                      </span>
                    ) : (
                      '—'
                    ),
                },
                { key: 'early', title: t('Ранние закрытия'), num: true, render: (s) => s.earlyEnds },
                { key: 'disc', title: t('Скидки'), num: true, render: (s) => s.discounts },
                {
                  key: 'short',
                  title: t('Недостача'),
                  num: true,
                  render: (s) => (
                    <Sum minor={s.shortfall} className={clsx(s.shortfall > 0 && 'font-semibold text-warning')} />
                  ),
                },
                { key: 'flags', title: t('Сигналы'), num: true, render: (s) => <FlagCounts flags={s.flags} /> },
              ]}
            />
          </Section>

          <Section
            title={who ? t('Сигналы · {name}', { name: who }) : t('Сигналы')}
            actions={
              staffId ? (
                <Button variant="ghost" size="sm" onClick={() => setStaffId(null)}>
                  {t('Все сотрудники')}
                </Button>
              ) : undefined
            }
          >
            {data.flags.length === 0 ? (
              <p className="flex items-center gap-2 text-[13px] text-dim">
                <CheckIcon size={15} strokeWidth={2} className="text-accent" />
                {t('Подозрительного не найдено')}
              </p>
            ) : (
              <ul className="flex flex-col divide-y divide-accent/[0.07]">
                {data.flags.map((f) => (
                  <li key={f.id} className="flex items-start gap-3 py-3 first:pt-0 last:pb-0">
                    <span className="mt-[7px]">
                      <Dot severity={f.severity} />
                    </span>
                    <div className="min-w-0 flex-1">
                      <p className="text-[13px] font-medium text-text">{flagText(f)}</p>
                      <p className="mt-1 text-xs text-muted">
                        <span className="tnum font-mono text-[11px]">{dateTime(f.at)}</span> · {f.staffName} ·{' '}
                        {t(SEVERITY_LABEL[f.severity])}
                      </p>
                    </div>
                    {f.amount > 0 && (
                      <Sum minor={f.amount} className="tnum shrink-0 font-mono text-[12.5px] font-semibold text-text" />
                    )}
                  </li>
                ))}
              </ul>
            )}
          </Section>

          {data.corrections && data.corrections.length > 0 && (
            <Section title={t('Отмены пополнений')} bodyClassName="p-2">
              <Table<AuditEntry>
                rows={data.corrections}
                rowKey={(e) => e.id}
                empty={t('Записей нет')}
                columns={[
                  {
                    key: 'at',
                    title: t('Время'),
                    width: '9rem',
                    render: (e) => <span className="tnum font-mono text-xs text-dim">{dateTime(e.at)}</span>,
                  },
                  { key: 'who', title: t('Сотрудник'), width: '11rem', render: (e) => e.staffName },
                  {
                    key: 'what',
                    title: t('Что'),
                    render: (e) => <span className="text-dim">{correctionDetail(e)}</span>,
                  },
                  {
                    key: 'amount',
                    title: t('Сумма'),
                    num: true,
                    width: '9rem',
                    render: (e) => <Sum minor={e.amount} />,
                  },
                ]}
              />
            </Section>
          )}

          {/* D-107: the curfew rests on the date of birth, so every change of it is here. */}
          {data.birthDates && data.birthDates.length > 0 && (
            <Section title={t('Изменения даты рождения')} bodyClassName="p-2">
              <Table<AuditEntry>
                rows={data.birthDates}
                rowKey={(e) => e.id}
                empty={t('Записей нет')}
                columns={[
                  {
                    key: 'at',
                    title: t('Время'),
                    width: '9rem',
                    render: (e) => <span className="tnum font-mono text-xs text-dim">{dateTime(e.at)}</span>,
                  },
                  {
                    key: 'who',
                    title: t('Кто'),
                    width: '11rem',
                    render: (e) => (e.meta['byPlayer'] === true ? t('Игрок на ПК') : e.staffName),
                  },
                  { key: 'client', title: t('Клиент'), render: (e) => String(e.meta['clientName'] ?? '') },
                  {
                    key: 'change',
                    title: t('Было → стало'),
                    width: '14rem',
                    render: (e) => (
                      <span className="tnum font-mono text-xs">
                        {dmy(e.meta['before'])} → {dmy(e.meta['after'])}
                      </span>
                    ),
                  },
                ]}
              />
            </Section>
          )}

          <Section title={t('Журнал действий')} bodyClassName="p-2">
            <Table<AuditEntry>
              rows={data.log}
              rowKey={(e) => e.id}
              empty={t('Записей нет')}
              columns={[
                {
                  key: 'at',
                  title: t('Время'),
                  width: '9rem',
                  render: (e) => <span className="tnum font-mono text-xs text-dim">{dateTime(e.at)}</span>,
                },
                { key: 'who', title: t('Сотрудник'), width: '11rem', render: (e) => e.staffName },
                {
                  key: 'what',
                  title: t('Действие'),
                  render: (e) => (
                    <span className="flex flex-wrap items-center gap-2">
                      <span className="font-medium">{t(ACTION_LABEL[e.action])}</span>
                      <span className="text-dim">{journalDetail(e)}</span>
                      {/* D-101: the owner's own money is in no shift on purpose. */}
                      {e.owner ? (
                        <Badge>{t('Владелец')}</Badge>
                      ) : (
                        MONEY.has(e.action) && e.shiftId === null && <Badge tone="warn">{t('без смены')}</Badge>
                      )}
                    </span>
                  ),
                },
                {
                  key: 'amount',
                  title: t('Сумма'),
                  num: true,
                  width: '9rem',
                  render: (e) => (e.amount > 0 ? <Sum minor={e.amount} /> : '—'),
                },
              ]}
            />
          </Section>
        </>
      )}

      <Thresholds />
    </OwnerPage>
  );
}
