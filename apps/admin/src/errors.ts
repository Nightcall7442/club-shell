import type { Money } from '@clubshell/contracts';
import { AdminError } from '@/api';
import { money, moneyExact } from '@/format';
import { t } from '@/i18n';

const ERROR_COPY: Record<string, string> = {
  insufficientFunds: 'Недостаточно средств на балансе',
  sessionAlreadyActive: 'На этом ПК или у клиента уже открыт сеанс',
  policyDenied: 'Действие запрещено правилами клуба',
  notFound: 'Не найдено',
  unauthorized: 'Вход истёк — войдите снова',
  forbidden: 'Доступно только владельцу',
  conflict: 'Действие сейчас невозможно',
  validation: 'Проверьте введённые данные',
  network: 'Нет связи с сервером клуба. Проверьте сеть и повторите',
  sessionNotActive: 'Сеанс уже завершён — карта обновлена',
  gameNotInstalled: 'Игра не установлена на этом ПК',
  gameLaunchFailed: 'Игра не запустилась на ПК',
  accountPoolExhausted: 'Свободных игровых аккаунтов нет — попробуйте позже',
  antiCheatBlocked: 'Античит не даёт запустить игру на этом ПК',
  agentOffline: 'ПК не на связи',
  timeout: 'ПК не ответил вовремя — повторите',
  serverUnavailable: 'Сервер клуба недоступен — повторите через минуту',
  internal: 'Ошибка на сервере клуба — повторите. Если повторится, сообщите владельцу',
  protocolError: 'Версии кассы и сервера не совпадают — обновите страницу',
  versionMismatch: 'Версии кассы и сервера не совпадают — обновите страницу',
  notImplemented: 'Сервер клуба этого пока не умеет',
};

const DETAIL_COPY: Record<string, string> = {
  blacklisted: 'Клиент в чёрном списке',
  minorCurfew: 'Несовершеннолетним нельзя играть в это время',
  // D-107/D-108: a member without a date of birth is never taken for an adult.
  birthDateRequired: 'Укажите дату рождения клиента',
  birthDateLocked: 'Дату рождения меняет только касса',
  shiftOpen: 'Смена уже открыта',
  noShift: 'Смена не открыта',
  shiftClosed: 'Смена не открыта — откройте смену, чтобы принимать деньги',
  pcBusy: 'ПК занят',
  cellTaken: 'Эта клетка уже занята другим ПК',
  pcNotReady: 'ПК готовится: диски игр ещё подключаются',
  taken: 'Уже занято',
  digits4to8: 'PIN — от 4 до 8 цифр',
  expired: 'Срок действия истёк',
  exhausted: 'Лимит использований исчерпан',
  // A `discountPct` promo code: no discount by code in v1, only bonus codes are redeemed.
  discountAtCheckout: 'Скидочный промокод не применяется — нужен бонусный',
  postpaidNotAllowed: 'Постоплата для гостей выключена в настройках клуба',
  tariffTime: 'Тариф сейчас не действует',
  tariffZone: 'Тариф не для этой зоны',
  pcMaintenance: 'ПК на обслуживании',
  postpaidSession: 'Сеанс на постоплате: продлевать не нужно',
  noDebt: 'Долга нет — он уже оплачен',
  notGuest: 'Выдать наличными можно только гостю',
  guestPlaying: 'Гость ещё играет — сначала завершите сеанс',
  staffOnly: 'Нужен вход кассира, ключ API не подходит',
  ownerOnly: 'Только владелец может это сделать',
  pcOccupied: 'На этом ПК идёт чужой сеанс',
  playerLock: 'Игрок сам заблокировал ПК: открыть его можно только его PIN или паролем',
  // Cash desk part 3
  outOfStock: 'Столько нет на складе',
  notSellable: 'Этот товар не продаётся на кассе',
  saleExists: 'Эта продажа уже проведена',
  alreadyVoided: 'Продажа уже аннулирована',
  saleShiftClosed: 'Продажа из закрытой смены — аннулировать её нельзя',
  voidWindow: 'Кассир аннулирует продажу только в первые 15 минут — обратитесь к владельцу',
  idempotencyKeyReused: 'Повтор с другими данными — начните действие заново',
  stockChanged: 'Остаток изменился, пока вы редактировали',
  sessionMoved: 'Сеанс уже не на этом ПК — карта обновлена',
  sessionEnding: 'Сеанс завершается',
  targetOffline: 'ПК не на связи',
  targetHasLocalSession: 'На ПК ещё не отправлен свой сеанс — подождите минуту',
  // D-91: a desk top-up taken back
  alreadyCancelled: 'Это пополнение уже отменено',
  topUpShiftClosed: 'Пополнение другой смены: её касса уже закрыта',
  notCorrectable: 'Это пополнение отменить нельзя: оно было оплатой сеанса или долга',
  cancelWindow: 'Кассир отменяет пополнение в течение 15 минут, позже — владелец',
  notOwnTopUp: 'Кассир отменяет только своё пополнение',
};

/** An amount the server sends as minor units or as a `Money`; null when neither. */
export function amountOf(v: unknown): number | null {
  if (typeof v === 'number' && Number.isFinite(v)) return v;
  return isMoney(v) ? v.amount : null;
}

/** Validation refusals with a meaning of their own, keyed by `field:reason` (a bare reason would catch unrelated ones). */
const VALIDATION_COPY: Record<string, string> = {
  'prepaid:package': 'Пакет продаётся только с предоплатой',
  'payment:postpaid': 'Постоплата берётся после сеанса, не сейчас',
  'payment:required': 'Гость платит сразу: нужна оплата',
  'note:required': 'Для «Другое» напишите комментарий',
  'note:min': 'Комментарий — не короче 3 символов',
  'note:max': 'Комментарий — не длиннее 200 символов',
  'amount:package': 'Пакет продаётся целиком, не по сумме',
  'amount:same': 'Это та же сумма',
  'registryValues:key': 'Ключ реестра — только под HKCU\\Software и не в разделе Policies',
  // D-107: the date of birth.
  'birthDate:required': 'Укажите дату рождения клиента',
  'birthDate:format': 'Дата рождения — в виде ДД.ММ.ГГГГ',
  'birthDate:future': 'Дата рождения не может быть в будущем',
  'birthDate:min': 'Клиенту должно быть не меньше 5 лет',
  'birthDate:max': 'Проверьте год рождения: больше 100 лет',
  'limits.minorCurfewEnd:format': 'Время — в виде ЧЧ:ММ',
  'birthdayGift.amount:min': 'Сумма подарка не может быть отрицательной',
  'birthdayGift.windowDays:max': 'Окно — не больше 30 дней',
};

function isMoney(v: unknown): v is Money {
  return typeof v === 'object' && v !== null && typeof (v as Money).amount === 'number';
}

/** A wait rounded up: `14 мин`, `3 ч` (a club-wide PIN lock lasts up to a day). */
function waitLabel(sec: number): string {
  const min = Math.max(1, Math.ceil(sec / 60));
  return min < 60 ? t('{n} мин', { n: min }) : t('{n} ч', { n: Math.ceil(min / 60) });
}

/**
 * Too many wrong PINs (D-76): how long, and who is locked out — this browser or address (`source`), every browser that
 * never signed in to the club (`club`: the desk that did still can), or every known one (`trusted`).
 */
function rateLimited(d: Record<string, unknown>): string {
  const sec = d['retryAfterSec'];
  if (typeof sec !== 'number') return t('Слишком много неверных PIN. Повторите позже');
  const copy =
    d['scope'] === 'club'
      ? 'Слишком много неверных PIN с новых устройств. Войдите с компьютера, где уже входили, или повторите через {wait}'
      : d['scope'] === 'trusted'
        ? 'Слишком много неверных PIN в клубе. Повторите через {wait}'
        : 'Слишком много неверных PIN. Повторите через {wait}';
  return t(copy, { wait: waitLabel(sec) });
}

/** Server error → one line for the cashier, in the console language. */
export function describe(e: unknown): string {
  if (e instanceof AdminError) {
    const d = e.details ?? {};
    // D-129: bonuses taken back by hand, more than the bonus account holds.
    if (e.code === 'insufficientFunds' && d['account'] === 'bonus' && isMoney(d['available'])) {
      return t('Столько бонусов нет: на бонусном счёте {available}', { available: moneyExact(d['available'].amount) });
    }
    // The server says how much was needed and how much the client has: the cashier sees the gap, not just "no money".
    if (e.code === 'insufficientFunds' && isMoney(d['required']) && isMoney(d['available'])) {
      return t('Не хватает {gap}: нужно {required}, на балансе {available}', {
        gap: money({ ...d['required'], amount: Math.max(0, d['required'].amount - d['available'].amount) }),
        required: money(d['required']),
        available: money(d['available']),
      });
    }
    // Amounts that changed under the cashier: the new figure, to the tiyin, so the next try is the right one.
    if (e.code === 'conflict') {
      const reason = d['reason'];
      if (reason === 'cashShort' && isMoney(d['available']))
        return t('В кассе только {available}', { available: moneyExact(d['available'].amount) });
      if (reason === 'debtChanged' && isMoney(d['debt']))
        return t('Долг изменился: {debt}', { debt: moneyExact(d['debt'].amount) });
      if (reason === 'payableChanged' && isMoney(d['payable']))
        return t('К выдаче теперь {payable}', { payable: moneyExact(d['payable'].amount) });
      if (reason === 'priceChanged' && amountOf(d['total']) !== null)
        return t('Цена изменилась: {total}', { total: moneyExact(amountOf(d['total']) ?? 0) });
      if (reason === 'outOfStock' && typeof d['available'] === 'number')
        return d['available'] > 0 ? t('На складе осталось {n} шт', { n: d['available'] }) : t('Товар закончился');
      if (reason === 'tariffZone') return t('Тариф не для зоны нового ПК — выберите другой');
      // D-90: the amount does not reach the shortest purchase.
      if (reason === 'amountTooLow' && typeof d['minutes'] === 'number' && amountOf(d['total']) !== null)
        return t('Мало: {time} стоят {sum}', {
          time: t('{n} мин', { n: d['minutes'] }),
          sum: moneyExact(amountOf(d['total']) ?? 0),
        });
      // D-91: the player spent part of the top-up already.
      // D-106: the bonus it gave already went on time — the top-up can be taken back only once that time is given back.
      if (reason === 'topUpSpent' && d['account'] === 'bonus' && isMoney(d['spendable']))
        return t('Бонус этого пополнения уже потрачен на время: на бонусах осталось {sum}', {
          sum: moneyExact(d['spendable'].amount),
        });
      if (reason === 'topUpSpent' && isMoney(d['spendable']))
        return t('Клиент уже потратил часть: на балансе можно вернуть только {sum}', {
          sum: moneyExact(d['spendable'].amount),
        });
    }
    if (e.code === 'validation') {
      // D-129: a cashier's manual bonus over the owner's cap of one operation.
      if (d['reason'] === 'limit' && isMoney(d['limit']))
        return t('Кассир может начислить не больше {sum} за раз', { sum: moneyExact(d['limit'].amount) });
      // D-108: a minor's purchase that would still run when the forbidden hours start.
      if (d['reason'] === 'curfew' && typeof d['maxMinutes'] === 'number') {
        const hours = { from: String(d['from'] ?? '22:00'), to: String(d['to'] ?? '06:00') };
        if (d['noBirthDate'] === true)
          return t('Дата рождения не указана: до {from} можно не больше {n} мин', { ...hours, n: d['maxMinutes'] });
        return d['maxMinutes'] > 0
          ? t('Несовершеннолетним нельзя играть с {from} до {to}: можно не больше {n} мин', {
              ...hours,
              n: d['maxMinutes'],
            })
          : t('Несовершеннолетним нельзя играть с {from} до {to}', hours);
      }
      const copy = VALIDATION_COPY[`${String(d['field'])}:${String(d['reason'])}`];
      if (copy) return t(copy);
    }
    if (d['rule'] === 'minorCurfew' && typeof d['from'] === 'string' && typeof d['to'] === 'string')
      return t('Несовершеннолетним нельзя играть с {from} до {to}', { from: d['from'], to: d['to'] });
    if (e.code === 'rateLimited') return rateLimited(d);
    const detail = [d['rule'], d['reason'], d['state'], d['code']].find(
      (v): v is string => typeof v === 'string' && v in DETAIL_COPY,
    );
    if (detail) return t(DETAIL_COPY[detail] as string);
    const copy = ERROR_COPY[e.code];
    if (copy) return t(copy);
    // A code this console does not know: never the server's English line, but what kind of failure it was.
    return e.status >= 500 ? t(ERROR_COPY['internal'] as string) : t('Действие не выполнено');
  }
  // The console's own refusals (`throw new Error(t('Корзина пуста'))`) are already copy.
  return e instanceof Error ? e.message : t('Действие не выполнено');
}

/** A refusal's amount to take next time (`debtChanged {debt}`, `payableChanged {payable}`, `priceChanged {total}`). */
export function changedAmount(e: unknown, reason: string, field: string): number | null {
  if (!(e instanceof AdminError) || e.code !== 'conflict' || e.details?.['reason'] !== reason) return null;
  return amountOf(e.details[field]);
}

/** The `reason` of a refusal, when the server named one. */
export function reasonOf(e: unknown): string | null {
  if (!(e instanceof AdminError)) return null;
  const d = e.details ?? {};
  const r = d['reason'] ?? d['rule'];
  return typeof r === 'string' ? r : null;
}

/** True for an answer that never came (no response or 5xx): the money may have been booked; retry under the same key. */
export function isLostAnswer(e: unknown): boolean {
  return e instanceof AdminError && (e.status === 0 || e.status >= 500);
}
