/**
 * "Автоматизация": the club's "if → then" rules as readable sentences, with an editor on the right and four ready
 * templates. Rules are part of the settings document; the server's rule engine (`club.ts`) runs them.
 */
import { useState } from 'react';
import clsx from 'clsx';
import { newKey, type AutomationRule, type BirthdayGift, type RuleAction, type RuleTrigger } from '@/api';
import { dateLocale, t } from '@/i18n';
import { money } from '@/format';
import { BoltIcon } from '@/icons';
import { useClubSettings } from '@/settings';
import {
  Button,
  EmptyState,
  Field,
  Input,
  MoneyInput,
  Note,
  NumberInput,
  PageHeader,
  SaveBar,
  Section,
  Toggle,
  inputCls,
} from '@/ui';
import { FieldGroup, OwnerPage } from './ownerKit';

type TriggerKind = RuleTrigger['kind'];
type ActionKind = RuleAction['kind'];

const TRIGGERS: { kind: TriggerKind; label: string }[] = [
  { kind: 'minutesLeft', label: 'Осталось минут до конца сеанса' },
  { kind: 'pcIdleMinutes', label: 'ПК свободен N минут' },
  { kind: 'visitCount', label: 'Каждый N-й визит клиента' },
  { kind: 'topupAtLeast', label: 'Пополнение от суммы' },
  { kind: 'sessionStarted', label: 'Начало сеанса' },
];

const ACTIONS: { kind: ActionKind; label: string }[] = [
  { kind: 'message', label: 'Сообщение на экран' },
  { kind: 'bonus', label: 'Бонус на бонусный счёт' },
  { kind: 'lockPc', label: 'Заблокировать ПК' },
  { kind: 'shutdownPc', label: 'Выключить ПК' },
  { kind: 'notifyOwner', label: 'Уведомить владельца' },
];

interface Draft {
  id: string | null;
  name: string;
  trigger: TriggerKind;
  value: number;
  action: ActionKind;
  text: string;
  amount: number;
}

const EMPTY: Draft = {
  id: null,
  name: '',
  trigger: 'minutesLeft',
  value: 5,
  action: 'message',
  text: '',
  amount: 1_000_000,
};

const TEMPLATES: { label: string; draft: Omit<Draft, 'id'> }[] = [
  {
    label: '5 минут до конца → сообщение',
    draft: {
      name: '5 минут до конца — предложить продлить',
      trigger: 'minutesLeft',
      value: 5,
      action: 'message',
      text: 'Осталось 5 минут. Добавьте время в кошельке, чтобы не прерывать игру.',
      amount: 0,
    },
  },
  {
    label: 'ПК свободен 30 мин → выключить',
    draft: {
      name: 'Свободный ПК 30 минут — выключить',
      trigger: 'pcIdleMinutes',
      value: 30,
      action: 'shutdownPc',
      text: '',
      amount: 0,
    },
  },
  {
    label: 'Каждый 10-й визит → бонус 10 000',
    draft: {
      name: 'Каждый 10-й визит — бонус 10 000',
      trigger: 'visitCount',
      value: 10,
      action: 'bonus',
      text: '',
      amount: 1_000_000,
    },
  },
  {
    label: 'Пополнение от 200 000 → бонус 20 000',
    draft: {
      name: 'Пополнение от 200 000 — бонус 20 000',
      trigger: 'topupAtLeast',
      value: 20_000_000,
      action: 'bonus',
      text: '',
      amount: 2_000_000,
    },
  },
];

const uzs = (minor: number): string => money({ amount: minor, currency: 'UZS' });

function triggerText(tr: RuleTrigger): string {
  switch (tr.kind) {
    case 'minutesLeft':
      return t('до конца сеанса осталось {n} мин', { n: tr.value });
    case 'pcIdleMinutes':
      return t('ПК свободен {n} мин', { n: tr.value });
    case 'visitCount':
      return t('каждый {n}-й визит клиента', { n: tr.value });
    case 'topupAtLeast':
      return t('пополнение от {sum}', { sum: uzs(tr.value) });
    case 'sessionStarted':
      return t('начался сеанс');
  }
}

function actionText(a: RuleAction): string {
  switch (a.kind) {
    case 'message':
      return t('сообщение на экран: «{text}»', { text: a.text });
    case 'bonus':
      return t('бонус {sum} на бонусный счёт', { sum: uzs(a.amount) });
    case 'lockPc':
      return t('заблокировать ПК');
    case 'shutdownPc':
      return t('выключить ПК');
    case 'notifyOwner':
      return t('уведомить владельца: «{text}»', { text: a.text });
  }
}

function toDraft(r: AutomationRule): Draft {
  return {
    id: r.id,
    name: r.name,
    trigger: r.trigger.kind,
    value: r.trigger.kind === 'sessionStarted' ? 0 : r.trigger.value,
    action: r.action.kind,
    text: r.action.kind === 'message' || r.action.kind === 'notifyOwner' ? r.action.text : '',
    amount: r.action.kind === 'bonus' ? r.action.amount : 0,
  };
}

function buildTrigger(d: Draft): RuleTrigger {
  return d.trigger === 'sessionStarted' ? { kind: 'sessionStarted' } : { kind: d.trigger, value: d.value };
}

function buildAction(d: Draft): RuleAction {
  switch (d.action) {
    case 'message':
    case 'notifyOwner':
      return { kind: d.action, text: d.text.trim() };
    case 'bonus':
      return { kind: 'bonus', amount: d.amount };
    default:
      return { kind: d.action };
  }
}

function problem(d: Draft): string | null {
  if (!d.name.trim()) return t('Укажите название');
  if (d.trigger !== 'sessionStarted' && !(d.value > 0)) return t('Укажите значение условия');
  if ((d.action === 'message' || d.action === 'notifyOwner') && !d.text.trim()) return t('Укажите текст');
  if (d.action === 'bonus' && !(d.amount > 0)) return t('Укажите сумму бонуса');
  return null;
}

function dateTime(iso: string): string {
  return new Date(iso).toLocaleString(dateLocale(), {
    day: '2-digit',
    month: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
  });
}

/**
 * One rule: a hairline row of the «Правила» panel. The rule being edited wears the inset accent bar; an off rule mutes
 * its name and sentence, not its switch or its buttons. «Удалить» asks once before it drops the rule from the draft.
 */
function RuleRow({
  rule,
  selected,
  onToggle,
  onEdit,
  onDelete,
}: {
  rule: AutomationRule;
  selected: boolean;
  onToggle: (v: boolean) => void;
  onEdit: () => void;
  onDelete: () => void;
}): JSX.Element {
  const [confirm, setConfirm] = useState(false);
  const off = !rule.enabled;
  return (
    <li
      className={clsx(
        'relative -mx-5 flex flex-wrap items-center gap-x-6 gap-y-3 border-t border-line/70 px-5 py-4 first:border-t-0',
        selected && 'bg-accent/[0.05]',
      )}
    >
      {selected && (
        <span
          aria-hidden="true"
          className="absolute bottom-3 left-0 top-3 w-0.5 bg-accent shadow-[0_0_10px_rgb(var(--c-accent)/0.8)]"
        />
      )}
      <Toggle ariaLabel={rule.name} checked={rule.enabled} onChange={onToggle} />
      {/* A phone: the rule's text takes the row beside the switch, the counter and the buttons go under it. */}
      <div className="flex min-w-0 flex-1 flex-col gap-1.5 max-md:basis-[calc(100%-4.25rem)]">
        <h3 className={clsx('truncate text-sm font-semibold max-md:whitespace-normal', off ? 'text-muted' : 'text-hi')}>
          {rule.name}
        </h3>
        <p className="text-[13px] leading-relaxed text-dim">
          <span className="label mr-1.5">{t('Если')}</span>
          <span className={off ? 'text-muted' : 'text-text'}>{triggerText(rule.trigger)}</span>
          <span className={clsx('mx-2', off ? 'text-muted' : 'text-accent')}>→</span>
          <span className="label mr-1.5">{t('то')}</span>
          <span className={off ? 'text-muted' : 'text-text'}>{actionText(rule.action)}</span>
        </p>
      </div>
      <div className="flex flex-col items-end gap-1.5 text-right max-md:w-full max-md:flex-row max-md:items-baseline max-md:gap-3 max-md:text-left">
        <span className="tnum font-mono text-[12.5px] font-medium text-text">
          {t('Сработало: {n}', { n: rule.fired })}
        </span>
        <span className="tnum font-mono text-[11px] text-muted">
          {rule.lastFiredAt ? dateTime(rule.lastFiredAt) : '—'}
        </span>
      </div>
      {confirm ? (
        <span className="flex items-center gap-1">
          <span className="mr-1 text-sm text-muted">{t('Удалить?')}</span>
          <Button variant="danger" size="sm" onClick={onDelete}>
            {t('Удалить')}
          </Button>
          <Button variant="ghost" size="sm" onClick={() => setConfirm(false)}>
            {t('Отмена')}
          </Button>
        </span>
      ) : (
        <div className="flex gap-1">
          <Button variant="ghost" size="sm" onClick={onEdit}>
            {t('Изменить')}
          </Button>
          <Button variant="tertiary" size="sm" onClick={() => setConfirm(true)}>
            {t('Удалить')}
          </Button>
        </div>
      )}
    </li>
  );
}

/**
 * «День рождения» (D-107): the server's own rule beside the owner's — a bonus on the bonus account (play time only, D-106)
 * once per birthday year, the first time the player plays within the window, and the message on the PC. Off with an
 * example amount until the owner turns it on.
 */
function BirthdayRule({ gift, onChange }: { gift: BirthdayGift; onChange: (g: BirthdayGift) => void }): JSX.Element {
  const up = (patch: Partial<BirthdayGift>): void => onChange({ ...gift, ...patch });
  const sample = gift.text.trim()
    ? gift.text.replace('{bonus}', uzs(gift.amount))
    : t('С днём рождения! +{sum} бонусов', { sum: uzs(gift.amount) });
  return (
    <Section title={t('День рождения')} className="mb-5" bodyClassName="gap-4">
      <div data-birthday-rule className="flex flex-wrap items-start gap-x-6 gap-y-3">
        <Toggle ariaLabel={t('День рождения')} checked={gift.enabled} onChange={(v) => up({ enabled: v })} />
        <p className={clsx('min-w-0 flex-1 text-[13px] leading-relaxed', gift.enabled ? 'text-text' : 'text-muted')}>
          <span className="label mr-1.5">{t('Если')}</span>
          {gift.windowDays > 0
            ? t('у клиента день рождения (± {n} дн.) и он играет в клубе', { n: gift.windowDays })
            : t('у клиента день рождения и он играет в клубе')}
          <span className={clsx('mx-2', gift.enabled ? 'text-accent' : 'text-muted')}>→</span>
          <span className="label mr-1.5">{t('то')}</span>
          {t('бонус {sum} на бонусный счёт и поздравление на экран, раз в год', { sum: uzs(gift.amount) })}
        </p>
        <span className="tnum font-mono text-[12.5px] font-medium text-text">
          {t('За год: {n}', { n: gift.fired ?? 0 })}
        </span>
      </div>
      <div className="grid gap-x-5 gap-y-4 sm:grid-cols-2 md:max-w-xl">
        <Field label={t('Сумма подарка')}>
          <MoneyInput compact value={gift.amount} onChange={(v) => up({ amount: v })} />
        </Field>
        <Field label={t('Окно, дней до и после')}>
          <NumberInput
            value={gift.windowDays}
            min={0}
            max={30}
            suffix={t('дн.')}
            onChange={(n) => up({ windowDays: Math.min(30, Math.max(0, n)) })}
          />
        </Field>
      </div>
      <Field
        label={t('Поздравление на экране')}
        hint={t('{bonus} — сумма. Пусто — «{sample}»', {
          bonus: '{bonus}',
          sample: t('С днём рождения! +{sum} бонусов', { sum: uzs(gift.amount) }),
        })}
      >
        <Input value={gift.text} maxLength={200} onChange={(e) => up({ text: e.target.value })} />
      </Field>
      <p className="text-[11.5px] leading-4 text-muted">
        {t('Игрок увидит: «{text}». Дата рождения — из карточки клиента; бонусы тратятся только на игровое время.', {
          text: sample,
        })}
      </p>
    </Section>
  );
}

function Editor({
  initial,
  onApply,
  onClose,
}: {
  initial: Draft;
  onApply: (d: Draft) => void;
  onClose: () => void;
}): JSX.Element {
  const [d, setD] = useState<Draft>(initial);
  const [tried, setTried] = useState(false);
  const up = (patch: Partial<Draft>): void => setD((x) => ({ ...x, ...patch }));
  const err = problem(d);

  const pickTrigger = (kind: TriggerKind): void => {
    const value =
      kind === d.trigger
        ? d.value
        : kind === 'minutesLeft'
          ? 5
          : kind === 'pcIdleMinutes'
            ? 30
            : kind === 'visitCount'
              ? 10
              : kind === 'topupAtLeast'
                ? 20_000_000
                : 0;
    up({ trigger: kind, value });
  };

  return (
    <Section
      variant="solid"
      title={d.id ? t('Правило') : t('Новое правило')}
      className="xl:sticky xl:top-0"
      actions={
        <Button variant="ghost" size="sm" onClick={onClose}>
          {t('Закрыть')}
        </Button>
      }
    >
      {!d.id && (
        <FieldGroup label={t('Шаблоны')}>
          <div className="grid grid-cols-2 gap-2">
            {TEMPLATES.map((tpl) => (
              <button
                key={tpl.label}
                type="button"
                onClick={() => {
                  setD({ id: null, ...tpl.draft, name: t(tpl.draft.name), text: tpl.draft.text && t(tpl.draft.text) });
                  setTried(false);
                }}
                className={clsx(
                  'choice focus-ring min-h-11 rounded-md px-3 py-2 text-left text-xs font-medium leading-snug',
                  d.name === t(tpl.draft.name) && 'choice-on',
                )}
              >
                {t(tpl.label)}
              </button>
            ))}
          </div>
        </FieldGroup>
      )}

      <Field label={t('Название')}>
        <Input value={d.name} onChange={(e) => up({ name: e.target.value })} />
      </Field>

      <FieldGroup label={t('Если')}>
        <div className="flex flex-col gap-1.5">
          {TRIGGERS.map((x) => (
            <button
              key={x.kind}
              type="button"
              aria-pressed={d.trigger === x.kind}
              onClick={() => pickTrigger(x.kind)}
              className={clsx(
                'choice focus-ring h-10 rounded-md px-3.5 text-left text-[13px]',
                d.trigger === x.kind && 'choice-on',
              )}
            >
              {t(x.label)}
            </button>
          ))}
        </div>
      </FieldGroup>

      {d.trigger === 'topupAtLeast' && (
        <Field label={t('Сумма пополнения от')}>
          <MoneyInput compact value={d.value} onChange={(v) => up({ value: v })} />
        </Field>
      )}
      {(d.trigger === 'minutesLeft' || d.trigger === 'pcIdleMinutes') && (
        <Field label={d.trigger === 'minutesLeft' ? t('Осталось минут') : t('Свободен минут')}>
          <NumberInput value={d.value} min={1} max={1440} suffix={t('мин')} onChange={(v) => up({ value: v })} />
        </Field>
      )}
      {d.trigger === 'visitCount' && (
        <Field label={t('Каждый N-й визит')}>
          <NumberInput value={d.value} min={1} max={1000} onChange={(v) => up({ value: v })} />
        </Field>
      )}

      <FieldGroup label={t('То')}>
        <div className="flex flex-col gap-1.5">
          {ACTIONS.map((x) => (
            <button
              key={x.kind}
              type="button"
              aria-pressed={d.action === x.kind}
              onClick={() => up({ action: x.kind })}
              className={clsx(
                'choice focus-ring h-10 rounded-md px-3.5 text-left text-[13px]',
                d.action === x.kind && 'choice-on',
              )}
            >
              {t(x.label)}
            </button>
          ))}
        </div>
      </FieldGroup>

      {(d.action === 'message' || d.action === 'notifyOwner') && (
        <Field label={t('Текст')}>
          <textarea
            rows={3}
            value={d.text}
            onChange={(e) => up({ text: e.target.value })}
            className={clsx(inputCls, 'h-auto resize-y py-2.5 leading-relaxed')}
          />
        </Field>
      )}
      {d.action === 'bonus' && (
        <Field label={t('Сумма бонуса')}>
          <MoneyInput compact value={d.amount} onChange={(v) => up({ amount: v })} />
        </Field>
      )}

      {tried && err && <p className="text-xs font-medium text-warning">{err}</p>}

      <div className="flex justify-end border-t border-accent/[0.08] pt-4">
        <Button
          variant="primary"
          onClick={() => {
            setTried(true);
            if (!err) onApply(d);
          }}
        >
          {d.id ? t('Применить') : t('Добавить правило')}
        </Button>
      </div>
    </Section>
  );
}

export default function AutomationPage(): JSX.Element {
  const st = useClubSettings();
  const [editing, setEditing] = useState<Draft | null>(null);
  const [editorKey, setEditorKey] = useState(0);
  const rules = st.draft?.automation ?? [];

  const open = (d: Draft): void => {
    setEditing(d);
    setEditorKey((k) => k + 1);
  };

  const apply = (d: Draft): void => {
    const trigger = buildTrigger(d);
    const action = buildAction(d);
    const name = d.name.trim();
    if (d.id) {
      st.set(
        'automation',
        rules.map((r) => (r.id === d.id ? { ...r, name, trigger, action } : r)),
      );
    } else {
      st.set('automation', [
        ...rules,
        { id: newKey(), name, enabled: true, trigger, action, fired: 0, lastFiredAt: null },
      ]);
    }
    setEditing(null);
  };

  return (
    <OwnerPage>
      <PageHeader
        title={t('Автоматизация')}
        caption={t('Настройка клуба')}
        actions={
          st.draft && (
            // The page's create action is the primary, unless the save bar's is on screen.
            <Button
              variant={st.dirty ? 'secondary' : 'primary'}
              onClick={() => open(EMPTY)}
              disabled={editing !== null && editing.id === null}
            >
              {t('Новое правило')}
            </Button>
          )
        }
      />
      {st.error && <Note tone="err">{st.error}</Note>}

      {st.draft && (
        <div className={clsx('grid items-start gap-5', editing && 'xl:grid-cols-[minmax(0,1fr)_400px]')}>
          <div className="flex min-w-0 flex-col">
            {st.draft.birthdayGift && (
              <BirthdayRule gift={st.draft.birthdayGift} onChange={(g) => st.set('birthdayGift', g)} />
            )}
            {rules.length > 0 && (
              <Section title={t('Правила')} bodyClassName="gap-0 pb-1 pt-0">
                <ul className="flex flex-col">
                  {rules.map((r) => (
                    <RuleRow
                      key={r.id}
                      rule={r}
                      selected={editing?.id === r.id}
                      onToggle={(v) =>
                        st.set(
                          'automation',
                          rules.map((x) => (x.id === r.id ? { ...x, enabled: v } : x)),
                        )
                      }
                      onEdit={() => open(toDraft(r))}
                      onDelete={() => {
                        st.set(
                          'automation',
                          rules.filter((x) => x.id !== r.id),
                        );
                        if (editing?.id === r.id) setEditing(null);
                      }}
                    />
                  ))}
                </ul>
              </Section>
            )}
            {rules.length === 0 && (
              <div className="glass-panel px-5 py-12">
                <EmptyState icon={<BoltIcon size={22} />} title={t('Правил пока нет')} />
              </div>
            )}
          </div>
          {editing && <Editor key={editorKey} initial={editing} onApply={apply} onClose={() => setEditing(null)} />}
        </div>
      )}

      <SaveBar
        dirty={st.dirty}
        saving={st.saving}
        onSave={() => void st.save()}
        onReset={() => {
          st.reset();
          setEditing(null);
        }}
        label={t('Есть несохранённые изменения')}
      />
    </OwnerPage>
  );
}
