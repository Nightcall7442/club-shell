/**
 * The full report of a shift (D-116, `GET /admin/shift/{id}/report`): the owner's «tap the closed shift, see everything».
 * Opened from the «Закрытие смены» / «Открытие смены» row of a feed, from «Отчёт смены» beside the Смена page's shift
 * picker, from a row of the shift history and from the Z just taken.
 *
 * One sheet, read top to bottom: who and when; the drawer (float, cash in by kind, cash out, expected, counted, the
 * difference with its sign, amber when there is one); the money by payment method, top-ups and the bar apart; every
 * top-up with its client, method and bonus (a cancelled one struck through); what was given back; the seats; the bar's
 * goods; the debts written off; the owner's own operations of those hours (D-101, not the cashier's, shown as a note);
 * then every operation, oldest first, in full (a tap unfolds a row). «Печать X/Z» prints the slip (a closed shift's as
 * a «Копия»), «CSV» saves the report as a table. Figures are the server's: nothing is summed here but the table's totals.
 */
import { useCallback, useEffect, useState, type ReactNode } from 'react';
import clsx from 'clsx';
import {
  clubApi,
  type Operation,
  type ReportClient,
  type ReportRefund,
  type ReportTopUp,
  type ShiftFullReport,
} from '@/api';
import { pcLabel } from '@/clientSearch';
import { useClub } from '@/club';
import { describe } from '@/errors';
import { exactDigits } from '@/format';
import { dateLocale, t } from '@/i18n';
import { DownloadIcon, PrintIcon } from '@/icons';
import { PAY_METHOD_LABEL, REASON_LABEL, TOPUP_CANCEL_REASON_LABEL, VOID_REASON_LABEL } from '@/labels';
import { Row, operationWhat } from '@/operations';
import { methodName } from '@/paybox';
import { ShiftReport, printDocument, slipNumber, type ReportMove } from '@/print';
import { useShift } from '@/shift';
import { Button, Note, Sheet, Sum, Well } from '@/ui';

const METHODS = ['cash', 'card', 'payme', 'click', 'uzum'] as const;

const PURPOSE_LABEL: Record<ReportTopUp['purpose'], string | null> = {
  topUp: null,
  session: 'за сеанс',
  debt: 'оплата долга',
  correction: 'исправление',
  api: 'через API',
};

const REFUND_LABEL: Record<ReportRefund['kind'], string> = {
  session: 'Возврат за время',
  topUpCancel: 'Отмена пополнения',
  shopVoid: 'Аннулирование бара',
  payout: 'Выдача гостю',
};

function stamp(iso: string): string {
  return new Date(iso).toLocaleString(dateLocale(), {
    day: '2-digit',
    month: '2-digit',
    year: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  });
}

function clock(iso: string): string {
  return new Date(iso).toLocaleTimeString(dateLocale(), { hour: '2-digit', minute: '2-digit' });
}

/** «11 ч 37 мин»: how long the shift ran (or runs). */
function lasted(from: string, to: string): string {
  const min = Math.max(0, Math.floor((Date.parse(to) - Date.parse(from)) / 60_000));
  const h = Math.floor(min / 60);
  return h > 0 ? t('{h} ч {m} мин', { h, m: min % 60 }) : t('{n} мин', { n: min });
}

/** A signed amount with a real minus: `+1 000`, `−1 000`, `0`. */
function signed(minor: number): string {
  return `${minor > 0 ? '+' : ''}${exactDigits(minor)}`;
}

function clientName(c: ReportClient | null): string {
  if (!c) return '—';
  return c.role === 'guest' ? t('Гость') : c.displayName;
}

function refundMethod(method: string): string {
  return method === 'balance' ? t('на баланс') : methodName(method);
}

function reasonLabel(kind: ReportRefund['kind'], code: string | null): string | null {
  if (!code) return null;
  const table: Record<string, string> =
    kind === 'shopVoid' ? VOID_REASON_LABEL : kind === 'topUpCancel' ? TOPUP_CANCEL_REASON_LABEL : REASON_LABEL;
  return t(table[code] ?? code);
}

/** A part of the report: a mono head on a fading rule (as the X / Z groups), an aside on the right, then its body. */
function Block({ label, aside, children }: { label: string; aside?: ReactNode; children: ReactNode }): JSX.Element {
  return (
    <section role="group" aria-label={label} className="flex min-w-0 flex-col gap-2.5">
      <div className="flex min-h-4 flex-wrap items-center gap-x-3 gap-y-1">
        <span className="font-mono text-[10.5px] font-semibold uppercase leading-none tracking-[0.2em] text-text">
          {label}
        </span>
        <span aria-hidden="true" className="h-px min-w-6 flex-1 bg-gradient-to-r from-accent/[0.18] to-accent/[0.04]" />
        {aside && <span className="label tracking-[0.14em]">{aside}</span>}
      </div>
      {children}
    </section>
  );
}

/** A line of {@link Lines}: label, figure and, for the last one, `strong`. */
type LineRow = [string, ReactNode] | [string, ReactNode, 'strong' | 'warn'];

/** Label · figure lines (the drawer's sum, the seats): the figure in mono, right-aligned. */
function Lines({ rows, label }: { rows: LineRow[]; label?: string }): JSX.Element {
  return (
    <dl aria-label={label} className="well flex flex-col gap-1.5 px-3.5 py-3 text-[13px] leading-5">
      {rows.map(([k, v, tone]) => (
        <div
          key={k}
          role="group"
          aria-label={k}
          className={clsx(
            'flex justify-between gap-3',
            tone === 'strong' && 'mt-0.5 border-t border-accent/[0.08] pt-2 font-semibold text-hi',
          )}
        >
          <dt className={clsx('min-w-0', tone === 'strong' ? 'text-hi' : 'text-dim')}>{k}</dt>
          <dd
            className={clsx(
              'tnum shrink-0 whitespace-nowrap font-mono text-[12.5px]',
              tone === 'warn' ? 'font-semibold text-warning' : 'text-text',
            )}
          >
            {v}
          </dd>
        </div>
      ))}
    </dl>
  );
}

/** One entry of a list (a top-up, a refund): time | what and who (wraps) | amount. */
function Entry({
  at,
  title,
  sub,
  amount,
  struck,
  badges,
}: {
  at: string;
  title: ReactNode;
  sub: string;
  amount: ReactNode;
  struck?: boolean;
  badges?: string[];
}): JSX.Element {
  return (
    <li className="grid grid-cols-[44px_minmax(0,1fr)_auto] items-start gap-x-2.5 border-t border-accent/[0.07] py-2">
      <span className="tnum font-mono text-[11px] font-medium leading-[18px] text-muted">{clock(at)}</span>
      <span className="min-w-0">
        <span className="flex flex-wrap items-center gap-x-1.5 gap-y-0.5 break-words text-[13px] font-medium leading-[18px] text-text">
          {(badges ?? []).map((b) => (
            <span
              key={b}
              className="inline-flex h-4 shrink-0 items-center rounded-sm border border-text/[0.16] px-1.5 font-mono text-[8.5px] font-semibold uppercase leading-none tracking-[0.12em] text-dim"
            >
              {b}
            </span>
          ))}
          <span className="min-w-0 break-words">{title}</span>
        </span>
        {sub && <span className="block break-words text-xs leading-4 text-muted">{sub}</span>}
      </span>
      <span
        className={clsx(
          'tnum whitespace-nowrap font-mono text-[12.5px] font-semibold leading-[18px]',
          struck ? 'text-muted line-through' : 'text-text',
        )}
      >
        {amount}
      </span>
    </li>
  );
}

/** The money by payment method: top-ups and the bar side by side, each method's sum, the totals. */
function MethodTable({ r }: { r: ShiftFullReport }): JSX.Element {
  const top = r.totals.topUpByMethod ?? {
    cash: r.totals.topUpCash,
    card: 0,
    payme: 0,
    click: 0,
    uzum: 0,
    other: r.totals.topUpOther,
  };
  const bar = r.totals.shopByMethod ?? { cash: 0, card: 0, payme: 0, click: 0, uzum: 0, balance: 0 };
  const rows: { id: string; label: string; top: number | null; bar: number | null }[] = [
    ...METHODS.map((m) => ({ id: m, label: t(PAY_METHOD_LABEL[m]), top: top[m], bar: bar[m] })),
    { id: 'other', label: t('Другое'), top: top.other, bar: null },
    { id: 'balance', label: t('С баланса'), top: null, bar: bar.balance },
  ];
  const topTotal = METHODS.reduce((a, m) => a + top[m], 0) + top.other;
  const barMoney = METHODS.reduce((a, m) => a + bar[m], 0);
  const cell = (v: number | null): ReactNode =>
    v === null ? (
      <span className="text-muted">—</span>
    ) : (
      <span className={clsx(v === 0 && 'text-muted')}>{exactDigits(v)}</span>
    );
  return (
    <div className="well overflow-x-auto px-1 py-1">
      <table
        aria-label={t('Деньги по способам оплаты')}
        className="tnum w-full border-collapse text-[12.5px] leading-5"
      >
        <thead>
          <tr className="label-sm text-left">
            <th className="px-2.5 py-2 font-semibold">{t('Способ')}</th>
            <th className="px-2.5 py-2 text-right font-semibold">{t('Пополнения')}</th>
            <th className="px-2.5 py-2 text-right font-semibold">{t('Бар')}</th>
            <th className="px-2.5 py-2 text-right font-semibold">{t('Всего')}</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => (
            <tr key={row.id} aria-label={row.label} className="border-t border-accent/[0.07]">
              <td className="px-2.5 py-1.5 text-dim">{row.label}</td>
              <td className="px-2.5 py-1.5 text-right font-mono">{cell(row.top)}</td>
              <td className="px-2.5 py-1.5 text-right font-mono">{cell(row.bar)}</td>
              <td className="px-2.5 py-1.5 text-right font-mono">{cell((row.top ?? 0) + (row.bar ?? 0))}</td>
            </tr>
          ))}
          <tr aria-label={t('Итого')} className="border-t border-accent/[0.14] font-semibold text-hi">
            <td className="px-2.5 py-2">{t('Итого')}</td>
            <td className="px-2.5 py-2 text-right font-mono">{exactDigits(topTotal)}</td>
            <td className="px-2.5 py-2 text-right font-mono">{exactDigits(barMoney + bar.balance)}</td>
            <td className="px-2.5 py-2 text-right font-mono">{exactDigits(topTotal + barMoney + bar.balance)}</td>
          </tr>
        </tbody>
      </table>
    </div>
  );
}

/** The drawer's moves of the report's feed, for the X / Z slip. */
function movesOf(ops: Operation[]): ReportMove[] {
  return ops.flatMap((op) =>
    op.kind === 'cashIn' || op.kind === 'cashOut' || op.kind === 'payout'
      ? [
          {
            at: op.at,
            kind: op.kind,
            amount: op.amount,
            reasonCode: op.reasonCode,
            note: op.note,
            who: op.kind === 'payout' ? (op.client?.displayName ?? null) : op.staffName,
          },
        ]
      : [],
  );
}

/** A cell of the CSV: quoted when it holds the separator, a quote or a line break. */
function csvCell(v: string | number | null | undefined): string {
  const s = v === null || v === undefined ? '' : String(v);
  return /[;"\n\r]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
}

/** Sums of the CSV in whole сум with the tiyin after a comma, as a spreadsheet in Russian reads them. */
const csvSum = (minor: number): string => (minor / 100).toFixed(2).replace('.', ',').replace(/,00$/, '');

/** The report as a `;` table (Excel in Russian / Uzbek opens it as is): the summary, top-ups, refunds, the operations. */
export function reportCsv(r: ShiftFullReport): string {
  const out: (string | number | null)[][] = [];
  const x = r.totals;
  out.push([t('Отчёт смены'), slipNumber(r.shift.id)]);
  out.push([t('Кассир'), r.shift.staffName]);
  out.push([t('Открыта'), stamp(r.shift.openedAt)]);
  out.push([t('Закрыта'), r.shift.closedAt ? stamp(r.shift.closedAt) : t('идёт')]);
  out.push([t('На начало смены'), csvSum(r.shift.openingCash)]);
  out.push([t('Ожидалось в кассе'), csvSum(r.expectedCash)]);
  out.push([t('Посчитано'), r.shift.closingCash === null ? null : csvSum(r.shift.closingCash)]);
  out.push([t('Расхождение'), r.difference === null ? null : csvSum(r.difference)]);
  out.push([]);
  out.push([t('Способ'), t('Пополнения'), t('Бар')]);
  for (const m of METHODS)
    out.push([t(PAY_METHOD_LABEL[m]), csvSum(x.topUpByMethod?.[m] ?? 0), csvSum(x.shopByMethod?.[m] ?? 0)]);
  out.push([t('Другое'), csvSum(x.topUpByMethod?.other ?? 0), null]);
  out.push([t('С баланса'), null, csvSum(x.shopByMethod?.balance ?? 0)]);
  out.push([]);
  out.push([t('Пополнения')]);
  out.push([t('Время'), t('Клиент'), t('Логин'), t('Сумма'), t('Способ'), t('Бонус'), t('Кассир'), t('Отметка')]);
  for (const p of r.topUps)
    out.push([
      stamp(p.at),
      clientName(p.client),
      p.client?.username ?? null,
      csvSum(p.amount),
      methodName(p.method),
      csvSum(p.bonus),
      p.staffName,
      [PURPOSE_LABEL[p.purpose] && t(PURPOSE_LABEL[p.purpose] ?? ''), p.cancelled ? t('отменено') : null]
        .filter(Boolean)
        .join(', '),
    ]);
  out.push([]);
  out.push([t('Возвраты и отмены')]);
  out.push([t('Время'), t('Что'), t('Клиент'), t('Сумма'), t('Как'), t('Причина'), t('Кассир')]);
  for (const f of r.refunds)
    out.push([
      stamp(f.at),
      t(REFUND_LABEL[f.kind]),
      clientName(f.client),
      csvSum(f.amount),
      refundMethod(f.method),
      [reasonLabel(f.kind, f.reasonCode), f.note].filter(Boolean).join(' · '),
      f.staffName,
    ]);
  out.push([]);
  out.push([t('Все операции')]);
  out.push([t('Время'), t('Операция'), t('Клиент'), t('ПК'), t('Касса'), t('Кассир')]);
  for (const op of r.operations)
    out.push([
      stamp(op.at),
      operationWhat(op),
      op.client ? clientName({ ...op.client, username: '' }) : null,
      op.pc ? pcLabel(op.pc.name) : null,
      op.drawer === 0 ? null : csvSum(op.drawer),
      op.staffName,
    ]);
  return `﻿${out.map((row) => row.map(csvCell).join(';')).join('\r\n')}\r\n`;
}

function download(name: string, text: string): void {
  const url = URL.createObjectURL(new Blob([text], { type: 'text/csv;charset=utf-8' }));
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  document.body.appendChild(a);
  a.click();
  a.remove();
  window.setTimeout(() => URL.revokeObjectURL(url), 1000);
}

/** The report's body (the sheet's, without its header): every part in turn. */
export function ShiftReportBody({ r }: { r: ShiftFullReport }): JSX.Element {
  const club = useClub();
  const x = r.totals;
  const s = r.sessions;
  const counted = r.shift.closingCash;
  const diff = r.difference;
  const cashTopUps = x.topUpCash - (x.apiCash ?? 0);
  const moves = r.operations.filter((op) => op.kind === 'cashIn' || op.kind === 'cashOut');
  const topUpSum = r.topUps.filter((p) => !p.cancelled).reduce((a, p) => a + p.amount, 0);
  const bonusSum = r.topUps.filter((p) => !p.cancelled).reduce((a, p) => a + p.bonus, 0);
  const refundSum = r.refunds.reduce((a, f) => a + f.amount, 0);
  const diffWord = diff === null ? null : diff < 0 ? t('недостача') : diff > 0 ? t('излишек') : t('без расхождения');

  return (
    <div className="flex flex-col gap-6">
      <dl
        aria-label={t('Смена')}
        className="grid grid-cols-2 gap-2 md:grid-cols-4 [&>div]:well [&>div]:flex [&>div]:min-w-0 [&>div]:flex-col [&>div]:gap-1.5 [&>div]:px-3.5 [&>div]:py-3"
      >
        <div role="group" aria-label={t('Кассир')}>
          <dt className="label-sm">{t('Кассир')}</dt>
          <dd className="break-words text-[13.5px] font-medium text-hi">{r.shift.staffName}</dd>
        </div>
        <div role="group" aria-label={t('Открыта')}>
          <dt className="label-sm">{t('Открыта')}</dt>
          <dd className="tnum font-mono text-[12.5px] text-hi">{stamp(r.shift.openedAt)}</dd>
        </div>
        <div role="group" aria-label={t('Закрыта')}>
          <dt className="label-sm">{t('Закрыта')}</dt>
          <dd className="tnum break-words font-mono text-[12.5px] text-hi">
            {r.shift.closedAt ? stamp(r.shift.closedAt) : <span className="font-sans text-accent">{t('идёт')}</span>}
            {r.shift.closedBy && r.shift.closedBy !== r.shift.staffName && (
              <span className="block font-sans text-xs text-muted">{r.shift.closedBy}</span>
            )}
          </dd>
        </div>
        <div role="group" aria-label={t('Длительность')}>
          <dt className="label-sm">{t('Длительность')}</dt>
          <dd className="text-[13.5px] font-medium text-hi">{lasted(r.shift.openedAt, r.shift.closedAt ?? r.at)}</dd>
        </div>
      </dl>

      <Block label={t('Касса')}>
        <div className="grid gap-3 md:grid-cols-[minmax(0,1fr)_260px]">
          <Lines
            label={t('Наличные в кассе')}
            rows={[
              [t('На начало смены'), <Sum key="o" minor={r.shift.openingCash} exact />],
              [t('+ наличные пополнения'), <Sum key="c" minor={cashTopUps} exact />],
              [t('+ наличные продажи бара'), <Sum key="b" minor={x.shopByMethod?.cash ?? 0} exact />],
              [t('+ внесения'), <Sum key="i" minor={x.cashIn ?? 0} exact />],
              [t('− изъятия, инкассация'), <Sum key="x" minor={x.cashOut ?? 0} exact />],
              [t('− выдачи гостям'), <Sum key="p" minor={x.payouts ?? 0} exact />],
              [t('= ожидалось'), <Sum key="e" minor={r.expectedCash} exact />, 'strong'],
            ]}
          />
          <div className="grid grid-cols-1 gap-2 max-md:grid-cols-3 max-[439px]:grid-cols-1">
            <Well
              groupLabel={t('Ожидалось в кассе')}
              label={t('Ожидалось в кассе')}
              value={exactDigits(r.expectedCash)}
              unit={t('сум')}
            />
            <Well
              groupLabel={t('Посчитано')}
              label={t('Посчитано')}
              value={counted === null ? '—' : exactDigits(counted)}
              unit={counted === null ? undefined : t('сум')}
              tone={counted === null ? 'muted' : undefined}
            />
            <Well
              groupLabel={t('Расхождение')}
              label={diffWord ? `${t('Расхождение')} · ${diffWord}` : t('Расхождение')}
              value={diff === null ? '—' : signed(diff)}
              unit={diff === null ? undefined : t('сум')}
              tone={diff === null ? 'muted' : diff !== 0 ? 'warn' : undefined}
            />
          </div>
        </div>
        {(x.apiCash ?? 0) > 0 && (
          <p className="text-xs text-muted">
            {t('Пополнения через API ({sum}) в кассу не попадают', {
              sum: `${exactDigits(x.apiCash ?? 0)} ${t('сум')}`,
            })}
          </p>
        )}
        {moves.length > 0 && (
          <ul aria-label={t('Внесения и изъятия')} className="flex flex-col">
            {moves.map((op) => (
              <Entry
                key={op.id}
                at={op.at}
                title={operationWhat(op)}
                sub={op.staffName}
                amount={`${op.kind === 'cashIn' ? '+' : '−'}${exactDigits(op.amount)}`}
              />
            ))}
          </ul>
        )}
      </Block>

      <Block label={t('Деньги по способам оплаты')}>
        <MethodTable r={r} />
        {(x.topUpCancelCount ?? 0) > 0 && (
          <p className="text-xs text-muted">
            {t('Отменённые пополнения ({n} на {sum}) уже вычтены из сумм', {
              n: x.topUpCancelCount ?? 0,
              sum: `${exactDigits(x.topUpCancels ?? 0)} ${t('сум')}`,
            })}
          </p>
        )}
      </Block>

      <Block
        label={t('Пополнения')}
        aside={t('{n} на {sum} · бонусов {bonus}', {
          n: r.topUps.filter((p) => !p.cancelled).length,
          sum: exactDigits(topUpSum),
          bonus: exactDigits(bonusSum),
        })}
      >
        {r.topUps.length === 0 ? (
          <p className="text-xs text-muted">{t('Пополнений не было')}</p>
        ) : (
          <ul aria-label={t('Пополнения')} className="flex flex-col">
            {r.topUps.map((p) => (
              <Entry
                key={p.id}
                at={p.at}
                struck={p.cancelled}
                badges={[
                  ...(p.cancelled ? [t('отменено')] : []),
                  ...(PURPOSE_LABEL[p.purpose] ? [t(PURPOSE_LABEL[p.purpose] ?? '')] : []),
                ]}
                title={
                  <>
                    {clientName(p.client)}
                    {p.client && p.client.role !== 'guest' && p.client.username && (
                      <span className="font-normal text-muted"> · {p.client.username}</span>
                    )}
                  </>
                }
                sub={[
                  methodName(p.method),
                  p.bonus > 0 ? t('бонус {sum}', { sum: `${exactDigits(p.bonus)} ${t('сум')}` }) : null,
                  p.staffName,
                ]
                  .filter(Boolean)
                  .join(' · ')}
                amount={exactDigits(p.amount)}
              />
            ))}
          </ul>
        )}
      </Block>

      <Block
        label={t('Возвраты и отмены')}
        aside={r.refunds.length > 0 ? `${r.refunds.length} · ${exactDigits(refundSum)}` : undefined}
      >
        {r.refunds.length === 0 ? (
          <p className="text-xs text-muted">{t('Возвратов не было')}</p>
        ) : (
          <ul aria-label={t('Возвраты и отмены')} className="flex flex-col">
            {r.refunds.map((f) => {
              const lines = f.kind === 'shopVoid' ? r.operations.find((op) => op.id === f.id)?.lines : null;
              return (
                <Entry
                  key={f.id}
                  at={f.at}
                  title={f.client ? `${t(REFUND_LABEL[f.kind])} · ${clientName(f.client)}` : t(REFUND_LABEL[f.kind])}
                  sub={[
                    refundMethod(f.method),
                    f.pc ? pcLabel(f.pc) : null,
                    lines && lines.length > 0
                      ? lines.map((l) => (l.qty > 1 ? `${l.title} ×${l.qty}` : l.title)).join(', ')
                      : null,
                    (f.bonus ?? 0) > 0
                      ? t('бонус снят {sum}', { sum: `${exactDigits(f.bonus ?? 0)} ${t('сум')}` })
                      : null,
                    f.correctedTo !== null
                      ? t('исправлено на {sum}', { sum: `${exactDigits(f.correctedTo)} ${t('сум')}` })
                      : null,
                    reasonLabel(f.kind, f.reasonCode),
                    f.note,
                    f.staffName,
                  ]
                    .filter(Boolean)
                    .join(' · ')}
                  amount={`−${exactDigits(f.amount)}`}
                />
              );
            })}
          </ul>
        )}
      </Block>

      <Block label={t('Сеансы')}>
        <div className="grid gap-3 md:grid-cols-2">
          <Lines
            label={t('Посадки')}
            rows={[
              [t('Посадок'), String(s.opened)],
              [t('из них гостей / клиентов'), `${s.guests} / ${s.members}`],
              [t('Продлений'), String(s.extended)],
              [t('Пакетов'), String(s.packages)],
              [t('Постоплата'), String(s.postpaid)],
              [t('Завершено с кассы'), String(s.ended)],
              [t('Пересадок'), String(s.moved)],
            ]}
          />
          <Lines
            label={t('Деньги за время')}
            rows={[
              [t('Списано за время'), <Sum key="c" minor={s.charged} exact />],
              [t('− возвращено за неиспользованное'), <Sum key="r" minor={s.refunded} exact />],
              [t('из них бонусами'), <Sum key="b" minor={s.bonusSpent} exact />],
              [t('Бонусов начислено'), <Sum key="n" minor={x.bonuses} exact />],
              // D-129: the part credited by hand at the desk, and what was taken back by hand.
              ...((x.manualBonuses ?? 0) > 0
                ? ([[t('из них вручную'), <Sum key="m" minor={x.manualBonuses ?? 0} exact />]] as LineRow[])
                : []),
              ...((x.manualBonusWithdrawn ?? 0) > 0
                ? ([
                    [t('Бонусов списано вручную'), <Sum key="w" minor={x.manualBonusWithdrawn ?? 0} exact />],
                  ] as LineRow[])
                : []),
              [t('= выручка за время'), <Sum key="t" minor={s.net} exact />, 'strong'],
            ]}
          />
        </div>
      </Block>

      <Block label={t('Бар')} aside={t('продаж {n} на {sum}', { n: r.bar.sales, sum: exactDigits(r.bar.sold) })}>
        {r.bar.voids > 0 && (
          <p className="text-xs text-warning">
            {t('Аннулировано: {n}', { n: r.bar.voids })} · {exactDigits(r.bar.voided)} {t('сум')}
          </p>
        )}
        {r.bar.items.length === 0 ? (
          <p className="text-xs text-muted">{t('Продаж не было')}</p>
        ) : (
          <div className="well overflow-x-auto px-1 py-1">
            <table aria-label={t('Проданные товары')} className="tnum w-full border-collapse text-[12.5px] leading-5">
              <thead>
                <tr className="label-sm text-left">
                  <th className="px-2.5 py-2 font-semibold">{t('Товар')}</th>
                  <th className="px-2.5 py-2 text-right font-semibold">{t('Кол-во')}</th>
                  <th className="px-2.5 py-2 text-right font-semibold">{t('Сумма')}</th>
                </tr>
              </thead>
              <tbody>
                {r.bar.items.map((i) => (
                  <tr key={i.title} aria-label={i.title} className="border-t border-accent/[0.07]">
                    <td className="break-words px-2.5 py-1.5 text-text">{i.title}</td>
                    <td className="px-2.5 py-1.5 text-right font-mono">{i.qty}</td>
                    <td className="px-2.5 py-1.5 text-right font-mono">{exactDigits(i.total)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </Block>

      {r.writeOffs.length > 0 && (
        <Block label={t('Списания долгов')} aside={exactDigits(r.writeOffs.reduce((a, w) => a + w.amount, 0))}>
          <ul aria-label={t('Списания долгов')} className="flex flex-col">
            {r.writeOffs.map((w) => (
              <Entry
                key={w.id}
                at={w.at}
                title={clientName(w.client)}
                sub={[w.reason, w.staffName].filter(Boolean).join(' · ')}
                amount={exactDigits(w.amount)}
              />
            ))}
          </ul>
          <p className="text-xs text-muted">{t('Без денег: в кассу и выручку не входят')}</p>
        </Block>
      )}

      {(r.manualBonuses ?? []).length > 0 && (
        <Block
          label={t('Бонусы вручную')}
          aside={exactDigits((r.manualBonuses ?? []).reduce((a, b) => a + (b.withdraw ? -b.amount : b.amount), 0))}
        >
          <ul aria-label={t('Бонусы вручную')} className="flex flex-col">
            {(r.manualBonuses ?? []).map((b) => (
              <Entry
                key={b.id}
                at={b.at}
                title={clientName(b.client)}
                sub={[b.withdraw ? t('списание') : null, b.reason, b.staffName].filter(Boolean).join(' · ')}
                amount={`${b.withdraw ? '−' : '+'}${exactDigits(b.amount)}`}
              />
            ))}
          </ul>
          <p className="text-xs text-muted">
            {t('Бонусы без оплаты: в кассу и выручку не входят, только на игровое время')}
          </p>
        </Block>
      )}

      {r.ownerOps && r.ownerOps.count > 0 && (
        <p role="note" aria-label={t('Операции владельца')} className="well px-3.5 py-3 text-xs leading-5 text-dim">
          {t(
            'Пока шла смена, владелец сам провёл операций: {n} (пополнения {topUps}, бар {shop}, выдачи {payouts} сум). Они не входят в эту смену и её кассу.',
            {
              n: r.ownerOps.count,
              topUps: exactDigits(r.ownerOps.topUps),
              shop: exactDigits(r.ownerOps.shop),
              payouts: exactDigits(r.ownerOps.payouts),
            },
          )}
          {(r.ownerOps.bonuses ?? 0) !== 0 && (
            <> {t('Бонусов вручную: {sum} сум.', { sum: exactDigits(r.ownerOps.bonuses ?? 0) })}</>
          )}
        </p>
      )}

      <Block label={t('Все операции')} aside={String(r.operations.length)}>
        <ol aria-label={t('Все операции')} className="flex flex-col">
          {r.operations.map((op) => (
            <Row key={op.id} op={op} club={club.clubName} roomy shiftStaff={null} />
          ))}
        </ol>
      </Block>
    </div>
  );
}

/** The report in a sheet: loads it, prints X / Z, saves the CSV; an open shift's is read again when its money moves. */
export function ShiftReportSheet({ shiftId, onClose }: { shiftId: string; onClose: () => void }): JSX.Element {
  const [report, setReport] = useState<ShiftFullReport | null>(null);
  const [error, setError] = useState<string | null>(null);
  const { version } = useShift();
  const club = useClub();

  const load = useCallback(async (): Promise<void> => {
    try {
      setReport(await clubApi.shiftReport(shiftId));
      setError(null);
    } catch (e) {
      setError(describe(e));
    }
  }, [shiftId]);

  useEffect(() => {
    void load();
  }, [load, version]);

  const print = (): void => {
    if (!report) return;
    void printDocument(
      <ShiftReport
        r={{
          type: report.open ? 'X' : 'Z',
          club: club.clubName,
          shift: report.shift,
          x: report.totals,
          expected: report.expectedCash,
          moves: movesOf(report.operations),
          at: new Date().toISOString(),
          copy: !report.open,
        }}
      />,
      'report',
    ).catch((e: unknown) => setError(describe(e)));
  };

  const title = report ? t('Отчёт смены № {n}', { n: slipNumber(report.shift.id) }) : t('Отчёт смены');
  return (
    <Sheet
      title={title}
      size="xl"
      onClose={onClose}
      caption={
        report
          ? `${stamp(report.shift.openedAt)} · ${report.shift.staffName}${report.open ? ` · ${t('идёт')}` : ''}`
          : undefined
      }
    >
      {report && (
        <div className="-mt-1 flex flex-wrap gap-2">
          <Button variant="utility" size="sm" onClick={print}>
            <PrintIcon size={16} />
            {report.open ? t('Печать X') : t('Печать Z')}
          </Button>
          <Button
            variant="utility"
            size="sm"
            onClick={() => download(`shift-${slipNumber(report.shift.id)}.csv`, reportCsv(report))}
          >
            <DownloadIcon size={16} />
            CSV
          </Button>
        </div>
      )}
      <Note note={error ? { text: error, tone: 'err' } : null} />
      {report ? <ShiftReportBody r={report} /> : !error && <p className="text-sm text-muted">…</p>}
    </Sheet>
  );
}
