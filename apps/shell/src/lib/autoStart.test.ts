/** `pnpm --filter @clubshell/shell test` (Node's own runner, which strips the types itself). */
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import type { Tariff } from '@clubshell/contracts';
// The contracts' own validity check (zones + time windows), from source: the wallet module has no imports.
import { tariffIsValidFor, type Weekday } from '../../../../packages/contracts-ts/src/wallet.ts';
import {
  classifyStartFailure,
  minuteCost,
  minutesCovered,
  payAsYouGoView,
  pickPayAsYouGoTariff,
  type PayAsYouGoInput,
} from './autoStart.ts';

const sum = (amount: number) => ({ amount: amount * 100, currency: 'UZS' });
const hourly = (id: string, price: number, extra: Partial<Tariff> = {}): Tariff => ({
  id,
  name: id,
  pricePerHour: sum(price),
  minMinutes: 30,
  maxMinutes: null,
  zones: [],
  timeWindows: [],
  isPackage: false,
  packageMinutes: null,
  packagePrice: null,
  ...extra,
});

const EVERY_DAY: Weekday[] = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'];
const STANDARD = hourly('standard', 12_000, { zones: ['Standard'] });
const VIP = hourly('vip', 20_000, { zones: ['VIP'] });
/** Cheapest, but only from 22:00 to 06:00. */
const NIGHT = hourly('night', 6_000, { timeWindows: [{ days: EVERY_DAY, from: '22:00', to: '06:00' }] });
/** Cheapest of all, but a package: never pay as you go. */
const PACK = hourly('pack', 1_000, { isPackage: true, packageMinutes: 180, packagePrice: sum(30_000) });
/** Weekday mornings only. */
const MORNING = hourly('morning', 9_000, {
  timeWindows: [{ days: ['mon', 'tue', 'wed', 'thu', 'fri'], from: '08:00', to: '12:00' }],
});

const ALL = [VIP, NIGHT, STANDARD, PACK, MORNING];
const pick = (day: Weekday, time: string, tariffs: Tariff[] = ALL): string | null =>
  pickPayAsYouGoTariff(tariffs, (t) => tariffIsValidFor(t, 'Standard', day, time))?.id ?? null;

describe('pickPayAsYouGoTariff', () => {
  it('takes the cheapest hourly tariff open now in this zone', () => {
    assert.equal(pick('wed', '15:00'), 'standard');
    // Night rate after 22:00, and still after midnight (the window started the evening before).
    assert.equal(pick('wed', '23:30'), 'night');
    assert.equal(pick('thu', '05:59'), 'night');
    assert.equal(pick('thu', '06:00'), 'standard');
    // Weekday mornings only.
    assert.equal(pick('tue', '09:00'), 'morning');
    assert.equal(pick('sat', '09:00'), 'standard');
  });

  it('never picks a package or a tariff of another zone', () => {
    assert.equal(pick('wed', '15:00', [PACK, VIP]), null);
  });
});

describe('the money of pay as you go', () => {
  it('prices a minute and the minutes the money still pays for', () => {
    // 15 000 UZS an hour: 250 a minute.
    assert.equal(minuteCost(sum(15_000)), 25_000);
    assert.equal(minuteCost(sum(12_001)), 20_002);
    // 50 000 on the account, 5 000 spent so far: 45 000 / 250 = 180 minutes.
    assert.equal(minutesCovered(sum(50_000).amount, sum(5_000).amount, sum(15_000)), 180);
    assert.equal(minutesCovered(sum(100).amount, sum(0).amount, sum(15_000)), 0);
    assert.equal(minutesCovered(100, 500, sum(15_000)), 0);
    assert.equal(minutesCovered(100, 0, null), null);
  });
});

describe('classifyStartFailure', () => {
  it('reads the reasons a start is refused', () => {
    assert.equal(classifyStartFailure('insufficientFunds', { required: sum(250) }), 'noFunds');
    assert.equal(classifyStartFailure('conflict', { reason: 'offlineUnavailable' }), 'offline');
    assert.equal(classifyStartFailure('agentOffline', undefined), 'offline');
    assert.equal(
      classifyStartFailure('policyDenied', { rule: 'birthDateRequired', reason: 'birthDateRequired' }),
      'curfewNoBirthDate',
    );
    assert.equal(classifyStartFailure('policyDenied', { rule: 'minorCurfew', from: '22:00', to: '06:00' }), 'error');
    assert.equal(classifyStartFailure('internal', null), 'error');
    assert.equal(classifyStartFailure('sessionAlreadyActive', null), null);
  });
});

/** A member with 50 000 UZS signed in on a Standard-zone PC, about to play. */
function view(patch: Partial<PayAsYouGoInput> = {}): string {
  return payAsYouGoView({
    isGuest: false,
    armed: true,
    starting: false,
    tariffsReady: true,
    tariff: STANDARD,
    funds: sum(50_000).amount,
    minute: minuteCost(STANDARD.pricePerHour),
    serverOnline: true,
    failure: null,
    ...patch,
  });
}

describe('payAsYouGoView', () => {
  it('starts at once after a sign-in with money', () => {
    assert.equal(view(), 'start');
    assert.equal(view({ starting: true }), 'starting');
  });

  it('waits for the tariffs and the balance', () => {
    assert.equal(view({ tariffsReady: false }), 'loading');
    assert.equal(view({ funds: null }), 'loading');
    assert.equal(view({ tariff: null }), 'noTariff');
  });

  it('asks for a top-up without money for a minute, and starts once it came', () => {
    assert.equal(view({ funds: 0 }), 'noFunds');
    assert.equal(view({ funds: -5_000 }), 'noFunds');
    assert.equal(view({ funds: 19_999 }), 'noFunds');
    assert.equal(view({ funds: 20_000 }), 'start');
    // The server said no: tried again only with more money than then.
    const failure = { kind: 'noFunds' as const, funds: 30_000 };
    assert.equal(view({ funds: 30_000, failure }), 'noFunds');
    assert.equal(view({ funds: 30_100, failure }), 'start');
  });

  it('waits for the club server', () => {
    assert.equal(view({ serverOnline: false }), 'offline');
    assert.equal(view({ failure: { kind: 'offline', funds: null } }), 'offline');
  });

  it('shows a refusal until it is tried again', () => {
    assert.equal(view({ failure: { kind: 'error', funds: null } }), 'error');
    assert.equal(view({ failure: { kind: 'curfewNoBirthDate', funds: null } }), 'curfewNoBirthDate');
  });

  it('after a session ended with money left, plays on only when asked', () => {
    assert.equal(view({ armed: false }), 'ended');
    // Without money it waits for a top-up all the same.
    assert.equal(view({ armed: false, funds: 0 }), 'noFunds');
  });

  it('sends a guest to the desk', () => {
    assert.equal(view({ isGuest: true }), 'guest');
  });
});
