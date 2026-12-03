// Screen 18's words and rules (US-06; DEC-048 items 4 and 5; the slice 8 boards' Notes, items 4, 5, 6, 12 and 14): the
// status line pieces, "Expires in N days" from 14 days before, "Last used" relative for a day, the custom date's range
// and the line under Expires, the request Create token sends, and the API's field errors in the boards' words. Runs
// with the repository's Node (type stripping loads the .ts module).
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';

import {
  createErrors,
  createRequest,
  customDateRange,
  expiresSoon,
  expiryDate,
  expiryLine,
  expiryText,
  isCustomDateInRange,
  lastUsedText,
  maskedToken,
  namesAfterLookup,
  tokenActor,
  tokenCount,
  tokenOfActor,
  tokenScopes,
  utcDate,
  utcMinute,
} from '../src/tokens.ts';

// The boards' clock: 2026-11-22, 10:16 UTC for the list, 14:05 UTC for the Create dialog.
const listNow = new Date('2026-11-22T10:16:00Z');
const dialogNow = new Date('2026-11-22T14:05:00Z');

describe('a token in the list', () => {
  it('shows by its last four characters', () => {
    assert.equal(maskedToken('a71d'), 'sxt_…a71d');
  });

  it('gives dates and minutes in UTC', () => {
    assert.equal(utcDate('2026-11-20T23:59:59Z'), '2026-11-20');
    assert.equal(utcMinute('2026-11-22T10:07:41.1234567Z'), '2026-11-22 10:07 UTC');
  });

  it('shows the last day a token works: a custom date ends at the end of that day, UTC (Notes item 5)', () => {
    // A preset counts from the moment of creation.
    assert.equal(expiryDate('2027-02-20T14:05:12.3456789Z'), '2027-02-20');
    // A custom date of 2027-02-20 expires at 00:00 UTC the day after.
    assert.equal(expiryDate('2027-02-21T00:00:00Z'), '2027-02-20');
    assert.equal(expiryDate('2027-03-01T00:00:00.0000000Z'), '2027-02-28');
  });

  it('says "Expires in N days" from 14 days before the date shown, on an active token only (Notes item 4)', () => {
    const active = (expiresAt) => ({ status: 'active', expiresAt });
    // The boards: owner sync, 2026-12-01, on 2026-11-22.
    assert.equal(expiresSoon(active('2026-12-01T10:00:00Z'), listNow), 'Expires in 9 days');
    assert.equal(expiresSoon(active('2026-12-01T23:00:00Z'), listNow), 'Expires in 9 days');
    // A custom date of 2026-12-01 works to its end: the same count as the date the list shows.
    assert.equal(expiresSoon(active('2026-12-02T00:00:00Z'), listNow), 'Expires in 9 days');
    assert.equal(expiresSoon(active('2026-12-06T23:59:00Z'), listNow), 'Expires in 14 days');
    assert.equal(expiresSoon(active('2026-12-07T00:00:00Z'), listNow), 'Expires in 14 days');
    assert.equal(expiresSoon(active('2026-12-07T08:00:00Z'), listNow), null);
    assert.equal(expiresSoon(active('2026-11-23T08:00:00Z'), listNow), 'Expires in 1 day');
    assert.equal(expiresSoon(active('2026-11-22T22:00:00Z'), listNow), 'Expires today');
    assert.equal(expiresSoon(active('2026-11-22T10:00:00Z'), listNow), null, 'expired since the list was read');
    assert.equal(expiresSoon({ status: 'revoked', expiresAt: '2026-12-01T10:00:00Z' }, listNow), null);
    assert.equal(expiresSoon({ status: 'expired', expiresAt: '2026-11-21T10:00:00Z' }, listNow), null);
  });

  it('says when it was used last: relative for a day, then the date, "Never" when it wasn’t (Notes item 12)', () => {
    assert.equal(lastUsedText(null, listNow), 'Never');
    assert.equal(lastUsedText('2026-11-22T10:15:30Z', listNow), 'just now');
    assert.equal(lastUsedText('2026-11-22T10:07:00Z', listNow), '9 min ago');
    assert.equal(lastUsedText('2026-11-22T08:14:00Z', listNow), '2 h ago');
    assert.equal(lastUsedText('2026-11-21T10:17:00Z', listNow), '23 h ago');
    assert.equal(lastUsedText('2026-11-21T10:16:00Z', listNow), '2026-11-21');
    assert.equal(lastUsedText('2026-09-30T17:02:00Z', listNow), '2026-09-30');
  });

  it('counts the tokens', () => {
    assert.equal(tokenCount(1), '1 token');
    assert.equal(tokenCount(4), '4 tokens');
    assert.equal(tokenCount(1200), '1,200 tokens');
  });
});

describe('Create token', () => {
  it('lists the four scopes in the API’s order, each with what it allows (DEC-048 item 4)', () => {
    assert.deepEqual(
      tokenScopes.map((s) => s.name),
      ['cis:read', 'cis:write', 'relationships:read', 'relationships:write'],
    );
    assert.ok(tokenScopes.every((s) => s.description.length > 0));
  });

  it('takes a custom date from tomorrow to 365 days ahead, UTC (DEC-048 item 5)', () => {
    assert.deepEqual(customDateRange(dialogNow), { min: '2026-11-23', max: '2027-11-22' });
    // Late in the UTC day is still that day.
    assert.deepEqual(customDateRange(new Date('2026-11-22T23:59:59Z')), { min: '2026-11-23', max: '2027-11-22' });
    // Across a leap day: 2028-02-29 is one of the 365.
    assert.deepEqual(customDateRange(new Date('2027-12-01T08:00:00Z')), { min: '2027-12-02', max: '2028-11-30' });
    assert.equal(isCustomDateInRange('2026-11-22', dialogNow), false);
    assert.equal(isCustomDateInRange('2026-11-23', dialogNow), true);
    assert.equal(isCustomDateInRange('2027-11-22', dialogNow), true);
    assert.equal(isCustomDateInRange('2027-11-23', dialogNow), false);
    assert.equal(isCustomDateInRange('', dialogNow), false);
    assert.equal(isCustomDateInRange('2027-2-20', dialogNow), false);
  });

  it('says when the token will expire: a preset from now, a date at its end (Notes item 5)', () => {
    assert.equal(expiryLine({ kind: 'days', days: 90 }, dialogNow), 'Expires 2027-02-20 14:05 UTC');
    assert.equal(expiryLine({ kind: 'days', days: 30 }, dialogNow), 'Expires 2026-12-22 14:05 UTC');
    assert.equal(expiryLine({ kind: 'days', days: 180 }, dialogNow), 'Expires 2027-05-21 14:05 UTC');
    assert.equal(expiryLine({ kind: 'date', date: '2027-02-20' }, dialogNow), 'Expires at the end of 2027-02-20, UTC');
    assert.equal(expiryLine({ kind: 'date', date: '' }, dialogNow), null);
    assert.equal(expiryLine({ kind: 'date', date: '2028-01-15' }, dialogNow), null, 'out of range: no line');
  });

  it('sends the name as typed, the scopes in their order, and one of the two expiries', () => {
    assert.deepEqual(createRequest(' nightly ', ['relationships:read', 'cis:read'], { kind: 'days', days: 90 }), {
      name: ' nightly ',
      scopes: ['cis:read', 'relationships:read'],
      expiresInDays: 90,
    });
    assert.deepEqual(createRequest('n', ['cis:write'], { kind: 'date', date: '2027-02-20' }), {
      name: 'n',
      scopes: ['cis:write'],
      expiresOn: '2027-02-20',
    });
  });

  it('puts the API’s field errors under their fields, in the boards’ words (Notes item 14)', () => {
    assert.deepEqual(createErrors({ name: ['Required'], scopes: ['Required'] }, '', dialogNow), {
      name: 'Enter a name.',
      scopes: 'Choose at least one scope.',
    });
    assert.deepEqual(createErrors({ name: ['Taken'], expiresOn: ['OutOfRange'] }, ' owner sync ', dialogNow), {
      name: 'A token named ‘owner sync’ already exists.',
      date: 'Choose a date from tomorrow to 2027-11-22.',
    });
    assert.deepEqual(createErrors({ expires: ['Required'] }, 'x', dialogNow), { date: 'Enter a date.' });
    assert.deepEqual(createErrors({ name: ['TooLong'] }, 'x', dialogNow), {
      name: 'Names are 100 characters at most.',
    });
    assert.deepEqual(createErrors({ name: ['InvalidText'], expiresOn: ['InvalidDate'] }, 'x', dialogNow), {
      name: 'Remove the line breaks and other control characters.',
      date: 'Enter the date as YYYY-MM-DD.',
    });
    assert.deepEqual(createErrors({}, 'x', dialogNow), {});
  });
});

describe('a token in the audit log', () => {
  it('gives its expiry as screen 18 words it: a preset to the minute, a custom date to the end of that day (Notes item 5)', () => {
    assert.equal(expiryText('2027-02-18T16:42:12.3456789Z'), '2027-02-18 16:42 UTC');
    // A custom date of 2027-02-20 is stored as 00:00 UTC the day after.
    assert.equal(expiryText('2027-02-21T00:00:00Z'), 'At the end of 2027-02-20, UTC');
    assert.equal(expiryText('2027-03-01T00:00:00.0000000Z'), 'At the end of 2027-02-28, UTC');
  });
});

describe('the audit log’s filter for a token', () => {
  it('is token: and its ID, as the API takes it (DEC-048)', () => {
    const id = '0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b';
    assert.equal(tokenActor(id), `token:${id}`);
    assert.equal(tokenOfActor(`token:${id}`), id);
    assert.equal(tokenOfActor(id), null);
    assert.equal(tokenOfActor('System'), null);
  });

  it('reads an ID in capitals in small letters, as the API gives IDs (the review of PR #91)', () => {
    const id = '0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b';
    assert.equal(tokenOfActor(`token:${id.toUpperCase()}`), id);
  });

  it('keeps a token it asked the names for, found or not, so a miss is asked once', () => {
    const asked = '0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b';
    const other = '0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5c';
    const known = namesAfterLookup({}, [{ id: other, name: 'owner sync' }], asked);
    assert.deepEqual(known, { [asked]: null, [other]: 'owner sync' });
    assert.equal(Object.hasOwn(known, asked), true);
    assert.deepEqual(namesAfterLookup(known, [{ id: asked, name: 'nightly export' }], asked), {
      [asked]: 'nightly export',
      [other]: 'owner sync',
    });
  });
});
