import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Locator, type Page, type Request } from '@playwright/test';

import {
  admin,
  auditFilters,
  auditFilterWidth,
  expectAccessible,
  INLINE_NAV,
  recordViolations,
  signIn,
  toast,
  useScheme,
} from './session';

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

/** The screen at 1280, 1100 and 390 px, for a look against the boards; then the window's own size again. */
async function shotsAt(page: Page, name: string) {
  if (!shots) return;
  const size = page.viewportSize() ?? { width: 1280, height: 720 };
  for (const width of [1280, 1100, 390]) {
    await page.setViewportSize({ width, height: size.height });
    await shot(page, `${name}-${width}`);
  }
  await page.setViewportSize(size);
}

/** A read of the token list (`GET /api/v1/tokens`). */
function isTokenList(request: Request): boolean {
  return request.method() === 'GET' && new URL(request.url()).pathname === '/api/v1/tokens';
}

/**
 * The horizontal space, in whole pixels, between the pieces an element draws in one row, left to right: its icons, its
 * words (each text without the spaces around it) and its badges. A token as who is 4 or 6 px apart on the boards.
 */
async function gaps(element: Locator): Promise<number[]> {
  return element.evaluate((root) => {
    const boxes: DOMRect[] = [];
    const visit = (node: Node) => {
      if (node instanceof SVGElement || (node instanceof HTMLElement && node.classList.contains('fui-Badge'))) {
        boxes.push(node.getBoundingClientRect());
      } else if (node instanceof Text) {
        const text = node.data;
        const start = text.search(/\S/);
        if (start < 0) return;
        const range = document.createRange();
        range.setStart(node, start);
        range.setEnd(node, text.trimEnd().length);
        boxes.push(range.getBoundingClientRect());
      } else if (!(node instanceof HTMLElement && getComputedStyle(node).position === 'absolute')) {
        node.childNodes.forEach(visit);
      }
    };
    visit(root);
    return boxes.slice(1).map((box, i) => Math.round(box.left - (boxes[i]?.right ?? box.left)));
  });
}

/**
 * The space between Create token's expiry presets, in whole pixels: from an option's words to the next option's circle
 * on the same line, and between lines (the boards: 16 px and 4 px).
 */
async function presetSpacing(dialog: Locator): Promise<{ between: number[]; lines: number[] }> {
  return dialog.getByRole('radiogroup', { name: 'Expires' }).evaluate((group) => {
    const radios = [...group.querySelectorAll('.fui-Radio')];
    const between: number[] = [];
    const lines: number[] = [];
    radios.forEach((radio, i) => {
      const previous = radios[i - 1];
      const label = previous?.querySelector('.fui-Radio__label');
      const circle = radio.querySelector('.fui-Radio__indicator');
      if (!previous || !label || !circle) return;
      const box = radio.getBoundingClientRect();
      const before = previous.getBoundingClientRect();
      if (Math.round(box.top) === Math.round(before.top)) {
        const words = document.createRange();
        words.selectNodeContents(label);
        between.push(Math.round(circle.getBoundingClientRect().left - words.getBoundingClientRect().right));
      } else {
        lines.push(Math.round(box.top - before.bottom));
      }
    });
    return { between, lines };
  });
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
  method: 'GET' | 'PUT' | 'POST',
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

/** Whether an element is as wide as its parent's content box: a stretched flex item, not one fitted to its content. */
async function spansItsRow(element: Locator): Promise<boolean> {
  return element.evaluate((child) => {
    const parent = child.parentElement;
    if (!parent) return false;
    const style = getComputedStyle(parent);
    const inner = parent.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
    return Math.abs(child.getBoundingClientRect().width - inner) < 1;
  });
}

/** The audit log's token Tag as board 45 measures it: its height and colours, its words' weight, its key and the space after it. */
async function tagLooks(tag: Locator) {
  return tag.evaluate((element) => {
    const style = getComputedStyle(element);
    const key = element.querySelector('.fui-Tag__media svg')?.getBoundingClientRect();
    const words = element.querySelector('.fui-Tag__primaryText');
    const range = document.createRange();
    if (words) range.selectNodeContents(words);
    return {
      height: Math.round(element.getBoundingClientRect().height),
      weight: words ? getComputedStyle(words).fontWeight : '',
      key: Math.round(key?.width ?? 0),
      afterKey: Math.round(range.getBoundingClientRect().left - (key?.right ?? 0)),
      border: style.borderTopColor,
      background: style.backgroundColor,
    };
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

/** A refusal that is neither a field's error nor the server's failure: a 409 as the API words one. */
function refused(code: string, title: string) {
  return { status: 409, contentType: 'application/problem+json', body: JSON.stringify({ title, status: 409, code }) };
}

/** A date this many days from today, UTC, as the date field takes it. */
function daysAhead(days: number): string {
  return new Date(Date.now() + days * 86_400_000).toISOString().slice(0, 10);
}

/** Creates a token on screen 18 through Create token (the page lists tokens already); its secret then shows. */
async function createToken(page: Page, name: string) {
  await page.getByRole('toolbar', { name: 'Page actions' }).getByRole('button', { name: 'Create token' }).click();
  const dialog = page.getByRole('dialog', { name: 'Create token' });
  await dialog.getByRole('textbox', { name: /^Name/ }).fill(name);
  await dialog.getByRole('checkbox', { name: 'cis:read' }).check();
  await dialog.getByRole('button', { name: 'Create token' }).click();
  await expect(page.getByRole('heading', { level: 2, name: `Token “${name}” created` })).toBeFocused();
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
    // The Scopes legend's asterisk sits 4 px after the word, as a field label's does; the presets are 16 px apart.
    await expect(dialog.locator('legend', { hasText: 'Scopes' }).locator('[aria-hidden="true"]')).toHaveCSS(
      'padding-left',
      '4px',
    );
    expect(await presetSpacing(dialog)).toEqual({ between: [16, 16, 16], lines: [] });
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

    // A refusal that is neither a field's error nor the server's failure: while the request runs, Create token keeps the
    // focus and takes no second press; then the refusal takes the focus, as the shared error bar does.
    const refusal = gate();
    await page.route('**/api/v1/tokens', async (route) => {
      if (route.request().method() !== 'POST') return route.continue();
      await refusal.opened;
      await route.fulfill(refused('test-refusal', 'A refusal made by the test.'));
    });
    const createButton = dialog.getByRole('button', { name: 'Create token' });
    await createButton.click();
    await expect(createButton).toHaveAttribute('aria-disabled', 'true');
    await expect(createButton).toBeFocused();
    const refusalAnswered = page.waitForResponse(
      (response) => new URL(response.url()).pathname === '/api/v1/tokens' && response.request().method() === 'POST',
    );
    refusal.open();
    await refusalAnswered;
    const refusalBar = dialog.locator('.fui-MessageBar', { hasText: 'A refusal made by the test.' }).locator('..');
    await expect(refusalBar).toBeFocused();
    await expect(createButton).not.toHaveAttribute('aria-disabled', 'true');
    await accessibleInBothThemes(page, 'Create token, refused');
    await shot(page, 'create-refused');
    await page.unrouteAll({ behavior: 'wait' });

    // The request fails: the shared error bar with Retry, and what was typed stays. The answer may have been lost after
    // the token was made, so the bar doesn't say that none was, and the list behind the dialog reads again.
    await page.route('**/api/v1/tokens', (route) =>
      route.request().method() === 'POST' ? route.fulfill(serverError) : route.continue(),
    );
    const readAfterCreate = page.waitForRequest(isTokenList);
    await dialog.getByRole('button', { name: 'Create token' }).click();
    await expect(
      dialog.getByText(
        'Couldn’t create the token. If the list shows it all the same, revoke it: its secret can’t be shown again.',
      ),
    ).toBeVisible();
    await readAfterCreate;
    await expect(name).toHaveValue('e2e owner sync');
    await accessibleInBothThemes(page, 'Create token, the request failed');
    await page.unrouteAll({ behavior: 'wait' });
    await dialog.getByRole('button', { name: 'Retry' }).click();

    // The secret shown once, above the table: the heading has the focus, the address stays the page's.
    await expect(dialog).toHaveCount(0);
    const heading = page.getByRole('heading', { level: 2, name: 'Token “e2e owner sync” created' });
    await expect(heading).toBeFocused();
    await expect(page.getByRole('note')).toContainText('Copy this token now. It cannot be shown again.');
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
    await expect(leave).toHaveAccessibleDescription(
      'The token “e2e owner sync” is shown only once. After you leave, it can’t be shown again.',
    );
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

    // The CI as a person left it: "Changed … by" spans its row, and its Tooltip's trigger with it; only a token's change
    // lines up the key, the name and the badge. Its type's icon is the one the usage panel shows later.
    await page.goto(`/ci/${vm}`);
    const byPerson = page.getByText(/^Changed .+ by /);
    await expect(byPerson).toContainText('Smoke Admin');
    expect(await spansItsRow(byPerson)).toBe(true);
    const vmIcon = await page
      .locator('.fui-Badge')
      .filter({ hasText: /^VirtualMachine$/ })
      .locator('svg')
      .innerHTML();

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
    expect(await spansItsRow(changed)).toBe(false);
    await expect(page.getByText('a removed account')).toHaveCount(0);
    await accessibleInBothThemes(page, 'a CI changed with a token');
    await shot(page, 'ci');
    await shotsAt(page, 'ci');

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
    // The key, the name and the badge are one row, 6 px apart, in the entry and after "by" in the detail.
    const entryWho = timeline.getByRole('button').first().locator('.fui-Badge', { hasText: 'API token' }).locator('..');
    expect(await gaps(entryWho)).toEqual([6, 6]);
    expect(await gaps(detail.locator('span').filter({ hasText: /^by\s/ }).first())).toEqual([6, 6, 6]);
    await shotsAt(page, 'history');

    // The token retires the CI and restores it: the detail's sentence names it, in an element that may hold its badge
    // (a paragraph may not).
    const current = await withToken(page, secret, 'GET', `/api/v1/cis/${vm}`);
    const retired = await withToken(page, secret, 'POST', `/api/v1/cis/${vm}/retire`, {}, current.etag ?? '');
    expect(retired.status).toBe(200);
    expect((await withToken(page, secret, 'POST', `/api/v1/cis/${vm}/restore`, {}, retired.etag ?? '')).status).toBe(
      200,
    );
    await page.reload();
    await timeline.getByRole('button', { name: /Retired/ }).click();
    await expect(detail).toContainText('retired this CI.');
    await expect(detail).toContainText('e2e owner sync');
    expect(await detail.locator('p .fui-Badge').count()).toBe(0);
    await accessibleInBothThemes(page, 'the History tab, retired by a token');
    await shot(page, 'history-retired');

    // View usage: the token's facts and its last actions, a link to the CI; focus on Close.
    await page.goto('/api-tokens');
    await expect(row).toContainText(/just now|\d+ min ago/);
    const menuButton = page.getByRole('button', { name: 'Actions for e2e owner sync' });
    await menuButton.click();
    // The menu is named by its button, 180 px wide, its right edge under the button's (the boards).
    const menu = page.getByRole('menu', { name: 'Actions for e2e owner sync' });
    await expect(menu.getByRole('menuitem', { name: 'View usage' })).toBeVisible();
    await expect(menu.getByRole('menuitem', { name: 'Revoke…' })).toBeVisible();
    const popover = page.locator('.fui-MenuPopover').filter({ has: menu });
    expect(await settledWidth(page, popover)).toBe(180);
    const right = async (element: Locator) => {
      const box = await element.boundingBox();
      return box ? box.x + box.width : Number.NaN;
    };
    expect(Math.abs((await right(popover)) - (await right(menuButton)))).toBeLessThan(1);
    await accessibleInBothThemes(page, 'a row’s menu');
    await shot(page, 'menu');
    await page.getByRole('menuitem', { name: 'View usage' }).click();
    const usage = page.getByRole('complementary', { name: 'Usage of e2e owner sync' });
    await expect(usage).toBeVisible();
    await expect(usage.getByRole('button', { name: 'Close' })).toBeFocused();
    const actions = usage.getByRole('table', { name: 'The last 20 actions of e2e owner sync, newest first' });
    const ciLink = actions.getByRole('row', { name: /CI changed/ }).getByRole('link', { name: 'tok-vm-01b' });
    await expect(ciLink).toBeVisible();
    // The CI's type icon beside its name, as the CI's page shows it.
    expect(await ciLink.locator('svg').innerHTML()).toBe(vmIcon);
    await expect(actions.getByRole('row', { name: /API token used/ })).toBeVisible();
    // The panel keeps its 400 px beside the table, whose one-line width is far larger (it once shrank to 1 px).
    expect(await settledWidth(page, usage)).toBe(400);
    await accessibleInBothThemes(page, 'the usage panel');
    await shot(page, 'usage');
    await shotsAt(page, 'usage');

    // "Open in audit log": the audit log filtered to the token, shown as its Tag.
    await usage.getByRole('link', { name: 'Open in audit log' }).click();
    await expect(page).toHaveURL(/\/audit\?actor=token%3A/);
    const tokenId = (new URL(page.url()).searchParams.get('actor') ?? '').slice('token:'.length);
    // At the boards' 1440 px: Actor holds the token's Tag in 280 px, Action keeps its 200 px, each arrow in its box.
    await page.setViewportSize({ width: 1440, height: 900 });
    const tag = page.getByRole('listbox', { name: 'Chosen actor' }).getByRole('option', {
      name: 'API token: e2e owner sync',
    });
    await expect(tag).toBeVisible();
    expect([await auditFilterWidth(page, 'Actor'), await auditFilterWidth(page, 'Action')]).toEqual([280, 200]);
    expect((await auditFilters(page)).arrowsOutside).toEqual([]);
    // The Tag as board 45 draws it in both themes: 24 px, its border and background, semibold, a 14 px key 4 px before
    // the words.
    const tagDrawn = { height: 24, weight: '600', key: 14, afterKey: 4 };
    expect(await tagLooks(tag)).toEqual({
      ...tagDrawn,
      border: 'rgb(224, 224, 224)',
      background: 'rgb(245, 245, 245)',
    });
    await useScheme(page, 'dark');
    expect(await tagLooks(tag)).toEqual({ ...tagDrawn, border: 'rgb(82, 82, 82)', background: 'rgb(56, 56, 56)' });
    await useScheme(page, 'light');
    const entry = page.getByRole('row', { name: /CI changed/ }).first();
    await expect(entry).toContainText('API token');
    await expect(entry).toContainText('e2e owner sync');
    const used = page.getByRole('row', { name: /API token used/ }).first();
    await expect(used).toBeVisible();
    // "API token used" is about the token the Actor column names: a dash on screen, "None" for a screen reader.
    const usedAffected = used.getByRole('cell').nth(4);
    await expect(usedAffected.getByText('—')).toHaveAttribute('aria-hidden', 'true');
    await expect(usedAffected.getByText('None', { exact: true })).toHaveCSS('position', 'absolute');
    await page
      .getByRole('button', { name: /^Show details for entry \d+: CI changed at / })
      .first()
      .click();
    const details = page.getByRole('definition').filter({ hasText: 'e2e owner sync' }).first();
    await expect(details).toContainText('API token');
    // The details' Actor: the key, the name and the badge in one row, 6 px apart.
    expect(await gaps(details)).toEqual([6, 6]);
    await accessibleInBothThemes(page, 'the audit log filtered to a token');
    await shot(page, 'audit');
    await shotsAt(page, 'audit');

    // The group "API tokens", whole: its three actions read as the group, in an Action field of 250 px.
    await page.getByRole('combobox', { name: 'Action' }).click();
    for (const label of ['API token created', 'API token revoked', 'API token used']) {
      await page.getByRole('menuitemcheckbox', { name: label, exact: true }).click();
    }
    await page.keyboard.press('Escape');
    await expect(page.getByRole('combobox', { name: 'Action' })).toHaveText(/API tokens \(3 actions\)/);
    await expect(page.getByRole('row', { name: /API token used/ }).first()).toBeVisible();
    await expect.poll(() => auditFilterWidth(page, 'Action')).toBe(250);
    expect((await auditFilters(page)).arrowsOutside).toEqual([]);

    // Removing the Tag clears the actor filter, and the Actor field keeps the focus, back in its 190 px.
    await tag.click();
    await expect(page).not.toHaveURL(/actor=/);
    await expect(page.getByRole('combobox', { name: 'Actor' })).toBeFocused();
    expect(await auditFilterWidth(page, 'Actor')).toBe(190);
    expect((await auditFilters(page)).arrowsOutside).toEqual([]);
    await page.setViewportSize({ width: 1280, height: 720 });

    // An address whose token the entries don't name, no token's ID or a token's ID in capitals, asks for the tokens at
    // most once and names the token when there is one: it once asked without end (the review of PR #91).
    for (const [id, tagName] of [
      ['00000000-0000-4000-8000-000000000000', 'API token'],
      [tokenId.toUpperCase(), 'API token: e2e owner sync'],
    ] as const) {
      let asked = 0;
      const count = (request: Request) => {
        if (isTokenList(request)) asked += 1;
      };
      page.on('request', count);
      await page.goto(`/audit?actor=token:${id}`);
      await expect(
        page.getByRole('listbox', { name: 'Chosen actor' }).getByRole('option', { name: tagName }),
      ).toBeVisible();
      await page.waitForTimeout(1500);
      page.off('request', count);
      expect(asked, `GET /api/v1/tokens for token:${id}`).toBeLessThanOrEqual(1);
    }

    // Revoke: the alert dialog, focus on Cancel; a failure in the dialog, then Retry; the Toast; the row reads Revoked.
    await page.goto('/api-tokens');
    await page.getByRole('button', { name: 'Actions for e2e owner sync' }).click();
    await page.getByRole('menuitem', { name: 'Revoke…' }).click();
    const revoke = page.getByRole('alertdialog', { name: 'Revoke token “e2e owner sync”?' });
    await expect(revoke.getByRole('button', { name: 'Cancel' })).toBeFocused();
    await expect(revoke.getByText(`Scripts using sxt_…${secret.slice(-4)} stop working at once.`)).toBeVisible();
    await accessibleInBothThemes(page, 'Revoke token');
    await shot(page, 'revoke');
    // Refused, as for a token revoked or expired meanwhile: while the request runs, Revoke token keeps the focus and
    // takes no second press; then the refusal takes the focus.
    const stale = gate();
    await page.route('**/api/v1/tokens/*/revoke', async (route) => {
      await stale.opened;
      await route.fulfill(
        refused('not-active', 'Only an active token can be revoked. This one is revoked or expired already.'),
      );
    });
    const revokeButton = revoke.getByRole('button', { name: 'Revoke token' });
    await revokeButton.click();
    await expect(revokeButton).toHaveAttribute('aria-disabled', 'true');
    await expect(revokeButton).toBeFocused();
    const staleAnswered = page.waitForResponse((response) => new URL(response.url()).pathname.endsWith('/revoke'));
    stale.open();
    await staleAnswered;
    const staleBar = revoke
      .locator('.fui-MessageBar', { hasText: 'Only an active token can be revoked.' })
      .locator('..');
    await expect(staleBar).toBeFocused();
    await accessibleInBothThemes(page, 'Revoke token, refused');
    await shot(page, 'revoke-refused');
    await page.unrouteAll({ behavior: 'wait' });
    // The answer may have been lost after the token was revoked: the bar doesn't say it still works, and the list reads again.
    await page.route('**/api/v1/tokens/*/revoke', (route) => route.fulfill(serverError));
    const readAfterRevoke = page.waitForRequest(isTokenList);
    await revoke.getByRole('button', { name: 'Revoke token' }).click();
    await expect(
      revoke.getByText('Couldn’t revoke the token. It may still work: check its status in the list.'),
    ).toBeVisible();
    await readAfterRevoke;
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
    // The error is an alert and leaves the focus on Close, where the panel puts it.
    await expect(usage.getByRole('alert')).toContainText('Couldn’t load the usage.');
    await expect(usage.getByRole('button', { name: 'Close' })).toBeFocused();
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
    // The presets wrap as whole options, 16 px apart on a line and 4 px between lines.
    const spacing = await presetSpacing(create);
    expect(spacing.lines.length).toBeGreaterThan(0);
    expect(spacing).toEqual({ between: spacing.between.map(() => 16), lines: spacing.lines.map(() => 4) });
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

    // The audit log's entry for the token made with a custom date: what it is about drawn as the key, the name and
    // "· API token" 6 px apart; its last four in the body font; its expiry in Create token's words. Measured in a
    // window wide enough for the three to share a line: the table's columns are equal, and in a narrower one
    // "· API token" wraps under the name, as the cell's other kinds do (issue #87, table widths).
    await page.setViewportSize({ width: 1920, height: 1080 });
    await page.goto('/audit?action=token.created');
    const createdEntry = page.getByRole('row', { name: /API token created/ }).filter({ hasText: 'e2e reader' });
    expect(await gaps(createdEntry.getByRole('cell').nth(4))).toEqual([6, 6]);
    await createdEntry.getByRole('button', { name: /^Show details for entry/ }).click();
    const lastFour = page.getByText(/^sxt_…[A-Za-z0-9]{4}$/);
    await expect(lastFour).toBeVisible();
    expect(await lastFour.evaluate((element) => getComputedStyle(element).fontFamily)).not.toMatch(
      /monospace|Consolas/i,
    );
    await expect(page.getByText(`At the end of ${daysAhead(10)}, UTC`, { exact: true })).toBeVisible();
    await accessibleInBothThemes(page, 'the audit log, a token made with a custom date');
    await shot(page, 'audit-created');
    await shotsAt(page, 'audit-created');

    expect(problems).toEqual([]);
  });

  // Back and Forward while a new token's secret shows (issue #94): the leave dialog asks, and the browser's history
  // stays as it was. The router once added an entry for each held move and another for Leave, and lost the entries
  // ahead of the page. Each case discards its secret before the next page load, and the one that can't comes last.
  test('Back and Forward at the leave dialog keep the browser history as it was', async ({ page }) => {
    await recordViolations(page);
    const problems: string[] = [];
    page.on('pageerror', (error) => problems.push(`page error: ${error.message}`));
    await signIn(page);
    const nav = page.locator(INLINE_NAV);
    const leave = page.getByRole('alertdialog', { name: 'Leave this page?' });
    const skip = page.getByRole('link', { name: 'Skip to content' });

    // Back, then Leave: the browser is on the page before, with API tokens still ahead of it.
    await nav.getByRole('link', { name: 'Search', exact: true }).click();
    await expect(page).toHaveURL(/\/search/);
    await nav.getByRole('link', { name: 'API tokens' }).click();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await createToken(page, 'e2e history back');
    await page.goBack();
    await expect(leave).toBeVisible();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await leave.getByRole('button', { name: 'Leave' }).click();
    await expect(page).toHaveURL(/\/search/);
    await page.goForward();
    await expect.soft(page, 'Forward after Back and Leave').toHaveURL(/\/api-tokens$/);

    // Two steps back at once (the Back button's list), then Leave: the browser is two pages back, and both are ahead.
    await page.goto('/search');
    await nav.getByRole('link', { name: 'Audit log' }).click();
    await expect(page).toHaveURL(/\/audit/);
    await nav.getByRole('link', { name: 'API tokens' }).click();
    await createToken(page, 'e2e history two steps');
    await page.evaluate(() => window.history.go(-2));
    await expect(leave).toBeVisible();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await leave.getByRole('button', { name: 'Leave' }).click();
    await expect(page).toHaveURL(/\/search/);
    await page.evaluate(() => window.history.go(2));
    await expect.soft(page, 'Two steps forward after two back and Leave').toHaveURL(/\/api-tokens$/);

    // A reload keeps each entry's place: Back after it is held, and Leave keeps the page ahead.
    await page.goto('/search');
    await nav.getByRole('link', { name: 'API tokens' }).click();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await page.reload();
    await createToken(page, 'e2e history reload');
    await page.goBack();
    await expect(leave).toBeVisible();
    await leave.getByRole('button', { name: 'Leave' }).click();
    await expect(page).toHaveURL(/\/search/);
    await page.goForward();
    await expect.soft(page, 'Forward after a reload, Back and Leave').toHaveURL(/\/api-tokens$/);

    // The skip link adds an entry the router didn't write. Back from it stays on the page and isn't held; the next Back
    // is held, and Leave keeps the page ahead.
    await page.goto('/search');
    await nav.getByRole('link', { name: 'API tokens' }).click();
    await createToken(page, 'e2e history skip link');
    await skip.focus();
    await page.keyboard.press('Enter');
    await expect(page).toHaveURL(/\/api-tokens#main$/);
    await page.goBack();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await expect(page.getByRole('textbox', { name: 'Token' })).toBeVisible();
    await expect(leave).toHaveCount(0);
    await page.goBack();
    await expect(leave).toBeVisible();
    await leave.getByRole('button', { name: 'Leave' }).click();
    await expect(page).toHaveURL(/\/search/);
    await page.goForward();
    await expect.soft(page, 'Forward after the skip link, Back twice and Leave').toHaveURL(/\/api-tokens$/);

    // Two steps back from the skip link's entry cross into entries the router numbered apart from it, so the number of
    // steps isn't known: the move is held with a new entry, as before, and never by reloading the page, which would
    // lose the secret.
    await page.goto('/search');
    await nav.getByRole('link', { name: 'API tokens' }).click();
    await createToken(page, 'e2e history unknown steps');
    await skip.focus();
    await page.keyboard.press('Enter');
    await expect(page).toHaveURL(/\/api-tokens#main$/);
    await page.evaluate(() => window.history.go(-2));
    await expect(leave).toBeVisible();
    await leave.getByRole('button', { name: 'Stay on this page' }).click();
    await expect(page.getByRole('textbox', { name: 'Token' })).toBeVisible();
    await expect(page).toHaveURL(/\/api-tokens#main$/);
    await page.getByRole('checkbox', { name: 'I have stored this token' }).check();
    await page.getByRole('button', { name: 'Done' }).click();

    // Back is held; the person then goes on to an earlier API tokens entry, which isn't held (it's the same page), and
    // the dialog stays open: Leave still goes to Search, where the held move was going (round 2's stop-time review).
    await page.goto('/api-tokens');
    await nav.getByRole('link', { name: 'Search', exact: true }).click();
    await expect(page).toHaveURL(/\/search/);
    await nav.getByRole('link', { name: 'API tokens' }).click();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await createToken(page, 'e2e history earlier entry');
    await page.goBack();
    await expect(leave).toBeVisible();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await page.evaluate(
      () =>
        new Promise((resolve) => {
          window.addEventListener('popstate', () => resolve(null), { once: true });
          window.history.go(-2);
        }),
    );
    await expect(page).toHaveURL(/\/api-tokens$/);
    await expect(leave).toBeVisible();
    await leave.getByRole('button', { name: 'Leave' }).click();
    await expect.soft(page, 'Leave after moving on to an earlier API tokens entry').toHaveURL(/\/search/);

    // Forward, then Stay: the secret stays, and Search is still ahead, so Forward asks again.
    await page.goto('/api-tokens');
    await nav.getByRole('link', { name: 'Search', exact: true }).click();
    await expect(page).toHaveURL(/\/search/);
    await page.goBack();
    await expect(page).toHaveURL(/\/api-tokens$/);
    await createToken(page, 'e2e history forward');
    await page.goForward();
    await expect(leave).toBeVisible();
    await leave.getByRole('button', { name: 'Stay on this page' }).click();
    await expect(page.getByRole('textbox', { name: 'Token' })).toBeVisible();
    await page.goForward();
    await expect.soft(leave, 'Forward again after Stay').toBeVisible();

    expect(problems).toEqual([]);
  });
});
