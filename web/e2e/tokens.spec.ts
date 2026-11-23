import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Locator, type Page } from '@playwright/test';

import { admin, expectAccessible, INLINE_NAV, recordViolations, signIn, toast, useScheme } from './session';

// Slice 8 in a real browser against the Compose stack (DEC-048; the boards `docs/design/screens/slice-8/`): screen 18,
// API tokens (the list, Create token and its errors, the secret shown once, Revoke, View usage), a token used from the
// page with `Authorization: Bearer …` changing a CI as itself, and the screens that then name it as who made the
// change: the CI's header and History tab, and the audit log filtered to the token. Axe in both themes on every new
// state, and no CSP or Trusted Types violation. With GOLDMARK_E2E_SCREENSHOTS set to a folder, each screen is saved
// there for a look against the boards.

const shots = process.env.GOLDMARK_E2E_SCREENSHOTS;

async function shot(page: Page, name: string) {
  if (!shots) return;
  mkdirSync(shots, { recursive: true });
  await page.waitForFunction(() => document.getAnimations().every((a) => a.playState !== 'running'));
  await page.screenshot({ path: join(shots, `tokens-${name}.png`), fullPage: true });
}

/**
 * Axe and the CSP check in the light theme, then the dark one, and back to light. The pointer is moved out of the way
 * first: a row it rests on after a click takes Fluent's hover colour, which is the pointer's state, not the page's.
 */
async function accessibleInBothThemes(page: Page, what: string) {
  await page.mouse.move(0, 0);
  await expectAccessible(page, what);
  await useScheme(page, 'dark');
  await expectAccessible(page, `${what} (dark)`);
  await useScheme(page, 'light');
}

/** An API call from the signed-in page itself (its cookies, an anti-forgery token, the browser's pinned certificate). */
async function call(
  page: Page,
  method: 'GET' | 'POST' | 'PUT',
  path: string,
  body?: unknown,
): Promise<{ status: number; json: Record<string, unknown> | null }> {
  return page.evaluate(
    async ({ method, path, body }) => {
      const headers: Record<string, string> = { Accept: 'application/json' };
      if (method !== 'GET') {
        const token = (await (await fetch('/api/v1/auth/antiforgery')).json()) as { token: string };
        headers['X-Goldmark-Antiforgery'] = token.token;
        headers['Content-Type'] = 'application/json';
      }
      const response = await fetch(path, {
        method,
        headers,
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      });
      const text = await response.text();
      return { status: response.status, json: text ? (JSON.parse(text) as Record<string, unknown>) : null };
    },
    { method, path, body },
  );
}

/**
 * A request a script would make with the token, from the page: the bearer token and nothing else (no anti-forgery
 * token). The page's cookies go along as a browser sends them; the API takes the token alone.
 */
async function withToken(
  page: Page,
  secret: string,
  method: 'GET' | 'PUT',
  path: string,
  body?: unknown,
  ifMatch?: string,
): Promise<{ status: number; etag: string | null }> {
  return page.evaluate(
    async ({ secret, method, path, body, ifMatch }) => {
      const headers: Record<string, string> = { Accept: 'application/json', Authorization: `Bearer ${secret}` };
      if (body !== undefined) headers['Content-Type'] = 'application/json';
      if (ifMatch) headers['If-Match'] = ifMatch;
      const response = await fetch(path, {
        method,
        headers,
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      });
      await response.text();
      return { status: response.status, etag: response.headers.get('ETag') };
    },
    { secret, method, path, body, ifMatch },
  );
}

/**
 * What makes the page wider than the window: nothing when it isn't; else the innermost elements past the window's
 * right edge that no scroll box of their own holds back, so a failure names them (as history.spec.ts measures it).
 */
async function stickingOut(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const width = document.documentElement.clientWidth;
    const over = Math.max(document.documentElement.scrollWidth, document.body.scrollWidth) - width;
    if (over <= 0) return [];
    const clipped = (e: Element): boolean => {
      for (let p = e.parentElement; p && p !== document.body; p = p.parentElement) {
        if (getComputedStyle(p).overflowX !== 'visible' && p.getBoundingClientRect().right <= width + 1) return true;
      }
      return false;
    };
    const out = [...document.querySelectorAll<HTMLElement>('body *')].filter((e) => {
      const box = e.getBoundingClientRect();
      return box.width > 0 && box.right > width + 1 && !clipped(e);
    });
    const named = out
      .filter((e) => !out.some((other) => other !== e && e.contains(other)))
      .slice(0, 6)
      .map(
        (e) =>
          `<${e.tagName.toLowerCase()} class="${String(e.className).split(' ').slice(0, 2).join(' ')}"> "${(e.textContent ?? '').trim().slice(0, 30)}" ends at ${Math.round(e.getBoundingClientRect().right)} of ${width}`,
      );
    return [`${over} px wider than the ${width} px window`, ...named];
  });
}

/** An element's width once Fluent's animations have ended: a dialog grows in from 85 % (as expectAccessible waits). */
async function settledWidth(page: Page, element: Locator): Promise<number> {
  await page.waitForFunction(() => document.getAnimations().every((a) => a.playState !== 'running'));
  return Math.round((await element.boundingBox())?.width ?? 0);
}

/** An answer the test holds back until it opens the gate (as history.spec.ts holds them). */
function gate() {
  let open = () => {};
  const opened = new Promise<void>((resolve) => {
    open = resolve;
  });
  return { open: () => open(), opened };
}

const serverError = {
  status: 500,
  contentType: 'application/problem+json',
  body: JSON.stringify({ title: 'A failure made by the test', status: 500 }),
};

/** A date this many days from today, UTC, as the date field takes it. */
function daysAhead(days: number): string {
  return new Date(Date.now() + days * 86_400_000).toISOString().slice(0, 10);
}

test.describe('slice 8 screens', () => {
  test.use({ reducedMotion: 'reduce' });
  test.describe.configure({ timeout: 300_000 });
  test.skip(!admin.userName || !admin.password || !admin.totpKey, 'needs GOLDMARK_E2E_ADMIN_* from compose-smoke.sh');

  test('a token made on screen 18 changes a CI as itself, is named as who on the CI and in the audit log, and stops when revoked', async ({
    page,
  }) => {
    await recordViolations(page);
    const problems: string[] = [];
    page.on('pageerror', (error) => problems.push(`page error: ${error.message}`));
    await signIn(page);
    await page
      .context()
      .grantPermissions(['clipboard-read', 'clipboard-write'], { origin: new URL(page.url()).origin });

    const created = await call(page, 'POST', '/api/v1/cis', { type: 'VirtualMachine', name: 'tok-vm-01' });
    expect(created.status).toBe(201);
    const vm = String(created.json?.id);

    // The navigation's Integration group, for Admins: API tokens, between Inventory and Administration.
    const nav = page.locator(INLINE_NAV);
    await expect(nav.getByText('Integration', { exact: true })).toBeVisible();
    await nav.getByRole('link', { name: 'API tokens' }).click();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await expect(page.getByRole('heading', { level: 1, name: 'API tokens' })).toBeVisible();
    await expect(page.getByRole('navigation', { name: 'Breadcrumb' })).toContainText('Integration');

    // No tokens yet: the empty block carries the one Create token, the header neither it nor the description.
    const empty = page.getByRole('region', { name: 'No API tokens' });
    await expect(empty.getByText('No API tokens yet.')).toBeVisible();
    await expect(page.getByRole('toolbar', { name: 'Page actions' })).toHaveCount(0);
    await accessibleInBothThemes(page, 'API tokens, empty');
    await shot(page, 'empty');

    // Create token as it opens: focus in Name, 90 days, the line that says when it ends.
    await empty.getByRole('button', { name: 'Create token' }).click();
    const dialog = page.getByRole('dialog', { name: 'Create token' });
    const name = dialog.getByRole('textbox', { name: /^Name/ });
    await expect(name).toBeFocused();
    await expect(dialog.getByRole('radio', { name: '90 days' })).toBeChecked();
    await expect(dialog.getByText(/^Expires \d{4}-\d{2}-\d{2} \d{2}:\d{2} UTC$/)).toBeVisible();
    await accessibleInBothThemes(page, 'Create token');
    await shot(page, 'create');

    // Errors appear on submit, under their fields, with focus on the first.
    await dialog.getByRole('button', { name: 'Create token' }).click();
    await expect(dialog.getByText('Enter a name.')).toBeVisible();
    await expect(dialog.getByText('Choose at least one scope.')).toBeVisible();
    await expect(name).toBeFocused();
    await accessibleInBothThemes(page, 'Create token, its errors');
    await shot(page, 'create-errors');

    // A custom date: the line says the token works to the end of it; out of range, no line, and on submit its error,
    // under the date, with focus on it.
    // An error goes once its field changes.
    await name.fill('e2e owner sync');
    await expect(dialog.getByText('Enter a name.')).toHaveCount(0);
    await dialog.getByRole('checkbox', { name: 'cis:read' }).check();
    await expect(dialog.getByText('Choose at least one scope.')).toHaveCount(0);
    await dialog.getByRole('checkbox', { name: 'cis:write' }).check();
    await dialog.getByRole('radio', { name: 'Custom date' }).check();
    const date = dialog.getByLabel(/^Date \(UTC\)/);
    await date.fill(daysAhead(30));
    await expect(dialog.getByText(`Expires at the end of ${daysAhead(30)}, UTC`)).toBeVisible();
    await accessibleInBothThemes(page, 'Create token, a custom date');
    await shot(page, 'create-custom');
    await date.fill(daysAhead(400));
    await expect(dialog.getByText(/^Expires at the end of/)).toHaveCount(0);
    await dialog.getByRole('button', { name: 'Create token' }).click();
    await expect(dialog.getByText(/^Choose a date from tomorrow to \d{4}-\d{2}-\d{2}\.$/)).toBeVisible();
    await expect(date).toBeFocused();
    await dialog.getByRole('radio', { name: '90 days' }).check();
    await expect(dialog.getByText(/^Expires \d{4}-\d{2}-\d{2} \d{2}:\d{2} UTC$/)).toBeVisible();

    // The request fails: the shared error bar with Retry, and what was typed stays.
    await page.route('**/api/v1/tokens', (route) =>
      route.request().method() === 'POST' ? route.fulfill(serverError) : route.continue(),
    );
    await dialog.getByRole('button', { name: 'Create token' }).click();
    await expect(dialog.getByText('Couldn’t create the token. No token was created.')).toBeVisible();
    await expect(name).toHaveValue('e2e owner sync');
    await accessibleInBothThemes(page, 'Create token, the request failed');
    await page.unrouteAll({ behavior: 'wait' });
    await dialog.getByRole('button', { name: 'Retry' }).click();

    // The secret shown once, above the table: the heading has the focus, the address stays the page's.
    await expect(dialog).toHaveCount(0);
    const heading = page.getByRole('heading', { level: 2, name: 'Token “e2e owner sync” created' });
    await expect(heading).toBeFocused();
    await expect(page.getByText(/Copy this token now\. It cannot be shown again\./)).toBeVisible();
    const field = page.getByRole('textbox', { name: 'Token' });
    const secret = await field.inputValue();
    expect(secret).toMatch(/^sxt_[A-Za-z0-9]{43}$/);
    expect(page.url()).not.toContain(secret);
    expect(await page.title()).not.toContain(secret);
    const done = page.getByRole('button', { name: 'Done' });
    await expect(done).toBeDisabled();
    const rows = page.getByRole('table', { name: 'API tokens, newest first' });
    await expect(rows.getByRole('row', { name: /e2e owner sync/ })).toBeVisible();
    await accessibleInBothThemes(page, 'the token shown once');
    await shot(page, 'shown-once');

    // Copy token: the Toast, the button keeps the focus, the clipboard holds the secret; Done still disabled.
    const copy = page.getByRole('button', { name: 'Copy token' });
    await copy.click();
    await expect(toast(page, 'Copied to clipboard')).toBeVisible();
    await expect(copy).toBeFocused();
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(secret);
    await expect(done).toBeDisabled();
    await shot(page, 'copied');

    // Leaving the page asks first; staying keeps the secret.
    await nav.getByRole('link', { name: 'Search', exact: true }).click();
    const leave = page.getByRole('alertdialog', { name: 'Leave this page?' });
    await expect(leave).toBeVisible();
    await expect(leave.getByRole('button', { name: 'Stay on this page' })).toBeFocused();
    await accessibleInBothThemes(page, 'leaving with the token shown');
    await leave.getByRole('button', { name: 'Stay on this page' }).click();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await expect(field).toHaveValue(secret);

    // Stored: Done is enabled, and the secret is gone.
    await page.getByRole('checkbox', { name: 'I have stored this token' }).check();
    await expect(done).toBeEnabled();
    await useScheme(page, 'dark');
    await expectAccessible(page, 'the token shown once, stored (dark)');
    await shot(page, 'stored-dark');
    await useScheme(page, 'light');
    await done.click();
    await expect(field).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Actions for e2e owner sync' })).toBeFocused();

    // The list: the status as icon and word, the scopes, never used yet, who created it.
    const row = rows.getByRole('row', { name: /e2e owner sync/ });
    await expect(row).toContainText('Active');
    await expect(row).toContainText('cis:read');
    await expect(row).toContainText('cis:write');
    await expect(row).toContainText('Never');
    await expect(row).toContainText(admin.userName);
    await expect(page.getByText('1 token', { exact: true })).toBeVisible();
    await accessibleInBothThemes(page, 'API tokens, the list');
    await shot(page, 'list');

    // A script uses the token: it reads the CI and renames it, without an anti-forgery token.
    const read = await withToken(page, secret, 'GET', `/api/v1/cis/${vm}`);
    expect(read.status).toBe(200);
    const renamed = await withToken(
      page,
      secret,
      'PUT',
      `/api/v1/cis/${vm}`,
      { name: 'tok-vm-01b', attributes: {} },
      read.etag ?? '',
    );
    expect(renamed.status).toBe(200);

    // The CI's header names the token as who: the key, its name and "API token", not a removed account.
    await page.goto(`/ci/${vm}`);
    await expect(page.getByRole('heading', { level: 1, name: 'tok-vm-01b' })).toBeVisible();
    const changed = page.getByText(/^Changed .+ by/);
    await expect(changed).toContainText('e2e owner sync');
    await expect(changed.getByText('API token', { exact: true })).toBeVisible();
    await expect(page.getByText('a removed account')).toHaveCount(0);
    await accessibleInBothThemes(page, 'a CI changed with a token');
    await shot(page, 'ci');

    // Its History tab: the change, by the token, in the timeline and the detail.
    await page.getByRole('tab', { name: 'History' }).click();
    const timeline = page.getByRole('group', { name: 'Timeline' });
    await expect(timeline.getByRole('button').first()).toHaveAccessibleName(/Changed Name.*e2e owner sync.*API token/);
    const detail = page.getByRole('region', { name: /^Change on / });
    await expect(detail).toContainText('by');
    await expect(detail).toContainText('e2e owner sync');
    await expect(detail.getByText('API token', { exact: true })).toBeVisible();
    await accessibleInBothThemes(page, 'the History tab with a token as who');
    await shot(page, 'history');

    // View usage: the token's facts and its last actions, a link to the CI; focus on Close.
    await page.goto('/api-tokens');
    await expect(row).toContainText(/just now|\d+ min ago/);
    await page.getByRole('button', { name: 'Actions for e2e owner sync' }).click();
    await expect(page.getByRole('menuitem', { name: 'View usage' })).toBeVisible();
    await expect(page.getByRole('menuitem', { name: 'Revoke…' })).toBeVisible();
    await accessibleInBothThemes(page, 'a row’s menu');
    await page.getByRole('menuitem', { name: 'View usage' }).click();
    const usage = page.getByRole('complementary', { name: 'Usage of e2e owner sync' });
    await expect(usage).toBeVisible();
    await expect(usage.getByRole('button', { name: 'Close' })).toBeFocused();
    const actions = usage.getByRole('table', { name: 'The last 20 actions of e2e owner sync, newest first' });
    await expect(
      actions.getByRole('row', { name: /CI changed/ }).getByRole('link', { name: 'tok-vm-01b' }),
    ).toBeVisible();
    await expect(actions.getByRole('row', { name: /API token used/ })).toBeVisible();
    // The panel keeps its 400 px beside the table, whose one-line width is far larger (it once shrank to 1 px).
    expect(await settledWidth(page, usage)).toBe(400);
    await accessibleInBothThemes(page, 'the usage panel');
    await shot(page, 'usage');

    // "Open in audit log": the audit log filtered to the token, shown as its Tag.
    await usage.getByRole('link', { name: 'Open in audit log' }).click();
    await expect(page).toHaveURL(/\/audit\?actor=token%3A/);
    const tag = page.getByRole('listbox', { name: 'Chosen actor' }).getByRole('option', {
      name: 'API token: e2e owner sync',
    });
    await expect(tag).toBeVisible();
    const entry = page.getByRole('row', { name: /CI changed/ }).first();
    await expect(entry).toContainText('API token');
    await expect(entry).toContainText('e2e owner sync');
    await expect(page.getByRole('row', { name: /API token used/ }).first()).toBeVisible();
    await page
      .getByRole('button', { name: /^Show details for entry \d+: CI changed at / })
      .first()
      .click();
    const details = page.getByRole('definition').filter({ hasText: 'e2e owner sync' }).first();
    await expect(details).toContainText('API token');
    await accessibleInBothThemes(page, 'the audit log filtered to a token');
    await shot(page, 'audit');

    // The group "API tokens", whole: its three actions read as the group.
    await page.getByRole('combobox', { name: 'Action' }).click();
    for (const label of ['API token created', 'API token revoked', 'API token used']) {
      await page.getByRole('menuitemcheckbox', { name: label, exact: true }).click();
    }
    await page.keyboard.press('Escape');
    await expect(page.getByRole('combobox', { name: 'Action' })).toHaveText(/API tokens \(3 actions\)/);
    await expect(page.getByRole('row', { name: /API token used/ }).first()).toBeVisible();

    // Removing the Tag clears the actor filter, and the Actor field keeps the focus.
    await tag.click();
    await expect(page).not.toHaveURL(/actor=/);
    await expect(page.getByRole('combobox', { name: 'Actor' })).toBeFocused();

    // Revoke: the alert dialog, focus on Cancel; a failure in the dialog, then Retry; the Toast; the row reads Revoked.
    await page.goto('/api-tokens');
    await page.getByRole('button', { name: 'Actions for e2e owner sync' }).click();
    await page.getByRole('menuitem', { name: 'Revoke…' }).click();
    const revoke = page.getByRole('alertdialog', { name: 'Revoke token “e2e owner sync”?' });
    await expect(revoke.getByRole('button', { name: 'Cancel' })).toBeFocused();
    await expect(revoke.getByText(`Scripts using sxt_…${secret.slice(-4)} stop working at once.`)).toBeVisible();
    await accessibleInBothThemes(page, 'Revoke token');
    await shot(page, 'revoke');
    await page.route('**/api/v1/tokens/*/revoke', (route) => route.fulfill(serverError));
    await revoke.getByRole('button', { name: 'Revoke token' }).click();
    await expect(revoke.getByText('Couldn’t revoke the token. It still works.')).toBeVisible();
    await accessibleInBothThemes(page, 'Revoke token, it failed');
    await page.unrouteAll({ behavior: 'wait' });
    await revoke.getByRole('button', { name: 'Retry' }).click();
    await expect(revoke).toHaveCount(0);
    await expect(toast(page, 'Token “e2e owner sync” revoked')).toBeVisible();
    await expect(row).toContainText('Revoked');
    await page.getByRole('button', { name: 'Actions for e2e owner sync' }).click();
    await expect(page.getByRole('menuitem', { name: 'View usage' })).toBeVisible();
    await expect(page.getByRole('menuitem', { name: 'Revoke…' })).toHaveCount(0);
    await page.keyboard.press('Escape');
    await accessibleInBothThemes(page, 'a revoked token');
    await shot(page, 'revoked');

    // Its next request is refused.
    expect((await withToken(page, secret, 'GET', `/api/v1/cis/${vm}`)).status).toBe(401);

    expect(problems).toEqual([]);
  });

  test('screen 18 loading and failing, a new token’s usage, and the page at 1100 px, 1024 px and on a phone', async ({
    page,
  }) => {
    await recordViolations(page);
    const problems: string[] = [];
    page.on('pageerror', (error) => problems.push(`page error: ${error.message}`));
    await signIn(page);
    const made = await call(page, 'POST', '/api/v1/tokens', {
      name: 'e2e reader',
      scopes: ['cis:read', 'relationships:read'],
      expiresOn: daysAhead(10),
    });
    expect(made.status).toBe(201);
    const isList = (url: URL) => url.pathname === '/api/v1/tokens';
    const rows = page.getByRole('table', { name: 'API tokens, newest first' });
    const reader = rows.getByRole('row', { name: /e2e reader/ });

    // Loading: the table's skeleton, "Loading tokens…".
    const list = gate();
    try {
      await page.route(isList, async (route) => {
        await list.opened;
        await route.continue();
      });
      await page.goto('/api-tokens');
      await expect(page.getByText('Loading tokens…')).toBeVisible();
      await expect(rows).toHaveAttribute('aria-busy', 'true');
      await accessibleInBothThemes(page, 'API tokens, loading');
      await shot(page, 'loading');
    } finally {
      list.open();
    }
    await expect(reader).toBeVisible();
    await page.unrouteAll({ behavior: 'wait' });

    // An active token ending within 14 days says so, beside its date.
    await expect(reader.getByText(/^Expires in (9|10) days$/)).toBeVisible();

    // The list's error: the shared error bar with Retry.
    await page.route(isList, (route) => route.fulfill(serverError));
    await page.goto('/api-tokens');
    await expect(page.getByText('Couldn’t load the tokens.')).toBeVisible();
    await accessibleInBothThemes(page, 'API tokens, the list’s error');
    await shot(page, 'error');
    await page.unrouteAll({ behavior: 'wait' });
    await page.getByRole('button', { name: 'Retry' }).click();
    await expect(reader).toBeVisible();

    // A new token's usage: "Not used yet."; then its loading and its error.
    const isUsage = (url: URL) => /^\/api\/v1\/tokens\/[^/]+\/usage$/.test(url.pathname);
    const usageAnswer = gate();
    const usage = page.getByRole('complementary', { name: 'Usage of e2e reader' });
    try {
      await page.route(isUsage, async (route) => {
        await usageAnswer.opened;
        await route.continue();
      });
      await page.getByRole('button', { name: 'Actions for e2e reader' }).click();
      await page.getByRole('menuitem', { name: 'View usage' }).click();
      await expect(usage.getByLabel('Loading the usage')).toBeVisible();
      await accessibleInBothThemes(page, 'the usage panel, loading');
      await shot(page, 'usage-loading');
    } finally {
      usageAnswer.open();
    }
    await expect(usage.getByText('Not used yet.')).toBeVisible();
    await expect(usage).toContainText('Never');
    await accessibleInBothThemes(page, 'the usage panel, not used yet');
    await shot(page, 'usage-empty');
    await page.unrouteAll({ behavior: 'wait' });
    await usage.getByRole('button', { name: 'Close' }).click();
    await expect(page.getByRole('button', { name: 'Actions for e2e reader' })).toBeFocused();
    await page.route(isUsage, (route) => route.fulfill(serverError));
    await page.getByRole('button', { name: 'Actions for e2e reader' }).click();
    await page.getByRole('menuitem', { name: 'View usage' }).click();
    await expect(usage.getByText('Couldn’t load the usage.')).toBeVisible();
    await accessibleInBothThemes(page, 'the usage panel, its error');
    await shot(page, 'usage-error');
    await page.unrouteAll({ behavior: 'wait' });
    await usage.getByRole('button', { name: 'Retry' }).click();
    await expect(usage.getByText('Not used yet.')).toBeVisible();

    // At 1100 px the panel is inline beside the table, and nothing is wider than the window.
    await page.setViewportSize({ width: 1100, height: 800 });
    await expect(usage).toBeVisible();
    expect(await settledWidth(page, usage)).toBe(400);
    expect(await stickingOut(page), 'API tokens at 1100 px with the usage panel').toEqual([]);
    await page.mouse.move(0, 0);
    await expectAccessible(page, 'API tokens at 1100 px');
    await shot(page, '1100');
    await usage.getByRole('button', { name: 'Close' }).click();

    // At 1024 px Created by, Created and Last used leave the table; the icon rail names API tokens in its Tooltip;
    // View usage is an overlay drawer.
    await page.setViewportSize({ width: 1024, height: 768 });
    await expect(page.getByRole('button', { name: 'Open navigation' })).toBeVisible();
    for (const column of ['Created by', 'Created', 'Last used']) {
      await expect(rows.getByRole('columnheader', { name: column, exact: true })).toHaveCount(0);
    }
    await expect(rows.getByRole('columnheader', { name: 'Expires', exact: true })).toBeVisible();
    const railItem = page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'API tokens' });
    await railItem.hover();
    await expect(page.getByRole('tooltip', { name: 'API tokens' })).toBeVisible();
    await page.mouse.move(0, 0);
    expect(await stickingOut(page), 'API tokens at 1024 px').toEqual([]);
    await accessibleInBothThemes(page, 'API tokens at 1024 px');
    await shot(page, '1024');
    await page.getByRole('button', { name: 'Actions for e2e reader' }).click();
    await page.getByRole('menuitem', { name: 'View usage' }).click();
    const overlay = page.getByRole('dialog', { name: 'Usage of e2e reader' });
    await expect(overlay.getByText('Not used yet.')).toBeVisible();
    await accessibleInBothThemes(page, 'the usage panel as an overlay drawer');
    await shot(page, '1024-usage');
    await overlay.getByRole('button', { name: 'Close' }).click();
    await expect(overlay).toHaveCount(0);

    // On a phone the table scrolls sideways in its box, from the keyboard too; Create token and View usage take the
    // full width.
    await page.setViewportSize({ width: 390, height: 844 });
    const box = page.getByRole('group', { name: 'API tokens, scrolls sideways' });
    await expect(box).toBeVisible();
    await box.focus();
    await page.keyboard.press('ArrowRight');
    await expect.poll(() => box.evaluate((element) => element.scrollLeft)).toBeGreaterThan(0);
    expect(await stickingOut(page), 'API tokens on a phone').toEqual([]);
    await accessibleInBothThemes(page, 'API tokens on a phone');
    await shot(page, 'phone');
    await page.getByRole('toolbar', { name: 'Page actions' }).getByRole('button', { name: 'Create token' }).click();
    const create = page.getByRole('dialog', { name: 'Create token' });
    await expect(create).toBeVisible();
    expect(await settledWidth(page, create)).toBeGreaterThanOrEqual(389);
    await accessibleInBothThemes(page, 'Create token on a phone');
    await shot(page, 'phone-create');
    await create.getByRole('button', { name: 'Cancel' }).click();
    await expect(create).toHaveCount(0);
    await page.getByRole('button', { name: 'Actions for e2e reader' }).click();
    await page.getByRole('menuitem', { name: 'View usage' }).click();
    const phoneUsage = page.getByRole('dialog', { name: 'Usage of e2e reader' });
    await expect(phoneUsage.getByText('Not used yet.')).toBeVisible();
    expect(await settledWidth(page, phoneUsage)).toBeGreaterThanOrEqual(389);
    await accessibleInBothThemes(page, 'the usage panel on a phone');
    await shot(page, 'phone-usage');

    expect(problems).toEqual([]);
  });
});
