/**
 * Screen 18's data and words (US-06; DEC-048 items 4 and 5; the slice 8 boards and their Notes): the API's shapes for a
 * token and its usage, its status, "Expires in N days", "Last used", the expiry a new token asks for and the line that
 * says when it ends, and the field errors of Create token. No relative imports: Node's type stripping loads this file
 * in tests/tokens.test.mjs.
 */

export type TokenStatus = 'active' | 'expired' | 'revoked';

/** Who created or revoked a token. */
export interface TokenPerson {
  id: string;
  name: string;
  userName: string;
}

/** A token as `GET /api/v1/tokens` lists it, newest first; never its secret. */
export interface ApiToken {
  id: string;
  name: string;
  lastFour: string;
  scopes: string[];
  createdAt: string;
  createdBy: TokenPerson;
  expiresAt: string;
  lastUsedAt: string | null;
  revokedAt: string | null;
  revokedBy: TokenPerson | null;
  /** Judged by the database's clock when the list was read. */
  status: TokenStatus;
}

/** `POST /api/v1/tokens`: the new token and its secret, the only time the secret is sent. */
export interface CreatedToken extends ApiToken {
  secret: string;
}

export type TokenOutcome = 'Succeeded' | 'Failed' | 'Blocked';

/** One of a token's latest actions, as the audit log records them (`GET /api/v1/tokens/{id}/usage`). */
export interface TokenUse {
  id: number;
  at: string;
  action: string;
  label: string;
  outcome: TokenOutcome;
  /** What the action was about: its audit target type (`Ci`, `Relationship`, `ApiToken`…), ID and name; a CI's type. */
  target: { type: string; id: string | null; name: string | null; ciType: string | null } | null;
}

export interface TokenUsage {
  token: ApiToken;
  entries: TokenUse[];
}

/** The scopes in the order the screen lists them, each with what it allows (DEC-048 item 4). */
export const tokenScopes: readonly { name: string; description: string }[] = [
  { name: 'cis:read', description: 'Read CIs, their types, search and history' },
  { name: 'cis:write', description: 'Create, change, retire and restore CIs' },
  { name: 'relationships:read', description: 'Read relationships and the graph' },
  { name: 'relationships:write', description: 'Add, change and end relationships' },
];

/** The expiry presets in days; 90 is the default (DEC-048 item 5). */
export const expiryPresets = [30, 90, 180] as const;

export type ExpiryPreset = (typeof expiryPresets)[number];

/** What Create token asks for: a preset, counted from the moment of creation, or a date that works to its end, UTC. */
export type Expiry = { kind: 'days'; days: ExpiryPreset } | { kind: 'date'; date: string };

export const statusLabels: Record<TokenStatus, string> = { active: 'Active', expired: 'Expired', revoked: 'Revoked' };

/** "Expires in N days" shows from this many days before, on an active token (the Notes board, item 4). */
export const soonDays = 14;

const dayMs = 86_400_000;

/** "sxt_…a71d": a token as the screen and the audit log show it, by its last four characters. */
export function maskedToken(lastFour: string): string {
  return `sxt_…${lastFour}`;
}

/** "2026-11-22": a moment's date, UTC. */
export function utcDate(iso: string): string {
  return new Date(iso).toISOString().slice(0, 10);
}

/** "2026-11-22 10:07 UTC": a moment to the minute, UTC. */
export function utcMinute(iso: string): string {
  const text = new Date(iso).toISOString();
  return `${text.slice(0, 10)} ${text.slice(11, 16)} UTC`;
}

/** Whether a token expires at midnight UTC: a custom date, which works to the end of the day before. */
function endsWithDay(expiresAt: string): boolean {
  return /T00:00:00(\.0+)?Z$/.test(expiresAt);
}

/**
 * The last day a token works, as the list shows its expiry: the date it expires, or the day before when it expires at
 * midnight UTC, since a custom date works to the end of that day (the Notes board, item 5).
 */
export function expiryDate(expiresAt: string): string {
  return endsWithDay(expiresAt)
    ? utcDate(new Date(new Date(expiresAt).getTime() - dayMs).toISOString())
    : utcDate(expiresAt);
}

/**
 * A token's expiry as an audit entry's details give it, in Create token's words: "2027-02-18 16:42 UTC" for a preset,
 * "At the end of 2027-02-20, UTC" for a custom date (the Notes board, item 5).
 */
export function expiryText(expiresAt: string): string {
  return endsWithDay(expiresAt) ? `At the end of ${expiryDate(expiresAt)}, UTC` : utcMinute(expiresAt);
}

/**
 * "Expires in 9 days" on an active token from 14 days before the date the list shows (its last day, UTC), counted in
 * days from today so the two agree; "Expires today" on that day; null otherwise.
 */
export function expiresSoon(token: Pick<ApiToken, 'status' | 'expiresAt'>, now: Date): string | null {
  if (token.status !== 'active' || new Date(token.expiresAt).getTime() <= now.getTime()) return null;
  const days = Math.round((Date.parse(expiryDate(token.expiresAt)) - Date.parse(utcDate(now.toISOString()))) / dayMs);
  if (days > soonDays) return null;
  return days === 0 ? 'Expires today' : `Expires in ${days} ${days === 1 ? 'day' : 'days'}`;
}

/** "Last used": "just now", "9 min ago" or "2 h ago" for a day, then the date (UTC); "Never" when it wasn't. */
export function lastUsedText(lastUsedAt: string | null, now: Date): string {
  if (!lastUsedAt) return 'Never';
  const minutes = Math.floor((now.getTime() - new Date(lastUsedAt).getTime()) / 60_000);
  if (minutes < 1) return 'just now';
  if (minutes < 60) return `${minutes} min ago`;
  if (minutes < 24 * 60) return `${Math.floor(minutes / 60)} h ago`;
  return utcDate(lastUsedAt);
}

/** The dates a custom expiry may take: tomorrow to 365 days ahead, UTC (the API judges by the database's clock). */
export function customDateRange(now: Date): { min: string; max: string } {
  const today = Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate());
  return {
    min: new Date(today + dayMs).toISOString().slice(0, 10),
    max: new Date(today + 365 * dayMs).toISOString().slice(0, 10),
  };
}

/** Whether a custom date is a date in its range ("YYYY-MM-DD" compares as text). */
export function isCustomDateInRange(date: string, now: Date): boolean {
  const { min, max } = customDateRange(now);
  return /^\d{4}-\d{2}-\d{2}$/.test(date) && date >= min && date <= max;
}

/**
 * The line under Expires: "Expires 2027-02-20 14:05 UTC" for a preset, counted from now; "Expires at the end of
 * 2027-02-20, UTC" for a date; null while the date is missing or out of range.
 */
export function expiryLine(expiry: Expiry, now: Date): string | null {
  if (expiry.kind === 'days')
    return `Expires ${utcMinute(new Date(now.getTime() + expiry.days * dayMs).toISOString())}`;
  return isCustomDateInRange(expiry.date, now) ? `Expires at the end of ${expiry.date}, UTC` : null;
}

/** The body of `POST /api/v1/tokens`. */
export function createRequest(
  name: string,
  scopes: readonly string[],
  expiry: Expiry,
): { name: string; scopes: string[]; expiresInDays?: number; expiresOn?: string } {
  const ordered = tokenScopes.map((s) => s.name).filter((s) => scopes.includes(s));
  return expiry.kind === 'days'
    ? { name, scopes: ordered, expiresInDays: expiry.days }
    : { name, scopes: ordered, expiresOn: expiry.date };
}

/** The fields of Create token, in the order a person meets them (focus goes to the first with an error). */
export const createFields = ['name', 'scopes', 'date'] as const;

export type CreateField = (typeof createFields)[number];

/**
 * The API's field errors in the boards' words, under the field each belongs to: the name's, the scopes', and the
 * expiry's under the custom date.
 */
export function createErrors(
  fieldErrors: Readonly<Record<string, readonly string[]>>,
  name: string,
  now: Date,
): Partial<Record<CreateField, string>> {
  const errors: Partial<Record<CreateField, string>> = {};
  const nameCode = fieldErrors.name?.[0];
  if (nameCode) {
    errors.name =
      nameCode === 'Required'
        ? 'Enter a name.'
        : nameCode === 'Taken'
          ? `A token named ‘${name.trim()}’ already exists.`
          : nameCode === 'TooLong'
            ? 'Names are 100 characters at most.'
            : 'Remove the line breaks and other control characters.';
  }
  if (fieldErrors.scopes?.length) errors.scopes = 'Choose at least one scope.';
  const dateCode = fieldErrors.expiresOn?.[0] ?? fieldErrors.expires?.[0] ?? fieldErrors.expiresInDays?.[0];
  if (dateCode) {
    errors.date =
      dateCode === 'OutOfRange'
        ? `Choose a date from tomorrow to ${customDateRange(now).max}.`
        : dateCode === 'Required'
          ? 'Enter a date.'
          : 'Enter the date as YYYY-MM-DD.';
  }
  return errors;
}

/** "4 tokens", "1 token". */
export function tokenCount(count: number): string {
  return `${count.toLocaleString('en-US')} ${count === 1 ? 'token' : 'tokens'}`;
}

/** The audit log's filter for what a token did (`actor=token:{id}`, DEC-048). */
export function tokenActor(id: string): string {
  return `token:${id}`;
}

/**
 * A token's ID from an audit log actor filter, or null for anything else: in small letters, as the API gives IDs, so
 * an address written in capitals names the same token.
 */
export function tokenOfActor(actor: string): string | null {
  return actor.startsWith('token:') ? actor.slice('token:'.length).toLowerCase() : null;
}

/**
 * The token names the audit log knows once it has asked for them (`GET /api/v1/tokens`) because of the token `asked`:
 * every token's name, and `asked` itself with null when no token has that ID, so a miss isn't asked again.
 */
export function namesAfterLookup(
  known: Readonly<Record<string, string | null>>,
  tokens: readonly { id: string; name: string }[],
  asked: string,
): Record<string, string | null> {
  return { ...known, [asked]: null, ...Object.fromEntries(tokens.map((token) => [token.id, token.name])) };
}
