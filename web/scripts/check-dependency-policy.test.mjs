// Tests for the dependency policy check. Run: node --test scripts/
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { after, beforeEach, describe, it } from 'node:test';
import { fileURLToPath } from 'node:url';

import {
  checkPolicy,
  EXACT_PACKAGE_VERSION,
  EXACT_VERSION,
  nameFromLockKey,
  parseLockfile,
  parseWorkspaceYaml,
} from './check-dependency-policy.mjs';

const webDir = join(dirname(fileURLToPath(import.meta.url)), '..');
const scratch = [];

/** Copies the real policy files into a temp dir so each test can mutate them. */
function fixture() {
  const dir = mkdtempSync(join(tmpdir(), 'goldmark-policy-'));
  scratch.push(dir);
  for (const file of ['package.json', 'dependency-allowlist.json', 'pnpm-workspace.yaml', '.npmrc', 'pnpm-lock.yaml']) {
    try {
      cpSync(join(webDir, file), join(dir, file));
    } catch {
      // pnpm-lock.yaml may not exist before the first install.
    }
  }
  return dir;
}

function editJson(dir, file, mutate) {
  const path = join(dir, file);
  const data = JSON.parse(readFileSync(path, 'utf8'));
  mutate(data);
  writeFileSync(path, JSON.stringify(data, null, 2));
}

function editText(dir, file, mutate) {
  const path = join(dir, file);
  writeFileSync(path, mutate(readFileSync(path, 'utf8')));
}

/**
 * The first package the lockfile holds at exactly one plain version (x.y.z, no prerelease) whose name the rules read as
 * a package name, so no test depends on the shape of one package or on an update. `scoped` picks a scoped name or an
 * unscoped one; `except` leaves out names the committed files already use.
 */
function lockedPackage(dir, { scoped = false, except = [] } = {}) {
  const { versions } = parseLockfile(readFileSync(join(dir, 'pnpm-lock.yaml'), 'utf8'));
  const single = [...versions].find(
    ([name, held]) =>
      held.size === 1 &&
      EXACT_VERSION.test([...held][0]) &&
      EXACT_PACKAGE_VERSION.test(`${name}@${[...held][0]}`) &&
      name.startsWith('@') === scoped &&
      !except.includes(name),
  );
  assert.ok(single, 'the lockfile holds no such package at exactly one plain version');
  return { name: single[0], version: [...single[1]][0] };
}

/** A YAML key or list item: a scoped name starts with "@", which YAML reads as an indicator, so it is quoted. */
const yamlText = (text) => (text.startsWith('@') ? `'${text}'` : text);

const DAY = 86_400_000;
const dayOf = (date) => date.toISOString().slice(0, 10);

/**
 * Prepares a copy for a test that injects `now`: every override and audit exception the files already hold gets a
 * review date 20 days after `now`, and every release-age exception they hold goes, its minimumReleaseAgeExclude line
 * and its entry both. Such a test is then not about the committed entries' real-calendar dates: an override goes when
 * its removal condition holds, a release-age exception once its version is 7 days old, and before its publish time an
 * injected `now` would read it as "in the future".
 */
function settle(dir, now) {
  editJson(dir, 'dependency-allowlist.json', (a) => {
    for (const entry of [...Object.values(a.overrides ?? {}), ...Object.values(a.auditIgnores ?? {})]) {
      entry.reviewBy = dayOf(new Date(now.getTime() + 20 * DAY));
    }
    if (a.releaseAgeExceptions) a.releaseAgeExceptions = {};
  });
  editText(dir, 'pnpm-workspace.yaml', (t) => withoutSetting(t, 'minimumReleaseAgeExclude'));
}

/**
 * pnpm-workspace.yaml's text without one top-level setting: its line and every blank, comment or indented line under
 * it, up to the next top-level setting, since a comment or a blank line may sit inside its list.
 */
function withoutSetting(text, key) {
  const lines = text.split('\n');
  const start = lines.findIndex((l) => l.startsWith(`${key}:`));
  if (start < 0) return text;
  let end = start + 1;
  while (end < lines.length && (lines[end].trim() === '' || /^\s/.test(lines[end]) || lines[end].startsWith('#')))
    end++;
  return [...lines.slice(0, start), ...lines.slice(end)].join('\n');
}

after(() => {
  for (const dir of scratch) rmSync(dir, { recursive: true, force: true });
});

describe('repository policy files', () => {
  // Without the calendar: a committed entry whose date has passed (an override's or audit exception's reviewBy, a
  // release-age exception's end) then fails the policy job, which runs with dates (`pnpm run policy`), and not this
  // test as well, where it would read as a broken test.
  it('pass the policy check as committed', () => {
    assert.deepEqual(checkPolicy(webDir, { reviewDates: false }), []);
  });
});

describe('test fixtures', () => {
  it('set a release-age list aside with comments and blank lines in it, and keep the next setting', () => {
    const dir = fixture();
    writeFileSync(
      join(dir, 'pnpm-workspace.yaml'),
      [
        'minimumReleaseAge: 10080',
        'minimumReleaseAgeExclude: # why',
        '  # until it ends',
        '  - a-package@1.0.0',
        '',
        "  - '@scope/b-package@2.0.0' # why",
        '# a comment at column 0',
        '  - c-package@3.0.0',
        "savePrefix: ''",
        '',
      ].join('\n'),
    );
    settle(dir, new Date('2026-11-20T12:00:00Z'));
    const { settings, errors } = parseWorkspaceYaml(readFileSync(join(dir, 'pnpm-workspace.yaml'), 'utf8'));
    assert.deepEqual(errors, []);
    assert.equal(settings.minimumReleaseAgeExclude, undefined);
    assert.equal(settings.minimumReleaseAge, '10080');
    assert.equal(settings.savePrefix, '');
  });
});

describe('direct dependencies', () => {
  let dir;
  beforeEach(() => {
    dir = fixture();
  });

  it('fails when a runtime dependency is not allow-listed', () => {
    editJson(dir, 'package.json', (p) => {
      p.dependencies = { ...p.dependencies, 'left-pad': '1.3.0' };
    });
    const errors = checkPolicy(dir);
    assert.ok(
      errors.some((e) => e.includes('"left-pad" is not in dependency-allowlist.json')),
      errors.join('\n'),
    );
  });

  it('fails when a dev dependency is not allow-listed', () => {
    editJson(dir, 'package.json', (p) => {
      p.devDependencies = { ...p.devDependencies, 'is-odd': '3.0.1' };
    });
    assert.ok(checkPolicy(dir).some((e) => e.includes('"is-odd" is not in dependency-allowlist.json')));
  });

  it('fails when a dev-only tool is added as a runtime dependency', () => {
    editJson(dir, 'package.json', (p) => {
      p.dependencies = { ...p.dependencies, vite: '1.0.0' };
    });
    assert.ok(checkPolicy(dir).some((e) => e.includes('"vite" is allow-listed as dev, not runtime')));
  });

  it('fails on version ranges and non-registry specs', () => {
    editJson(dir, 'package.json', (p) => {
      p.dependencies = { ...p.dependencies, react: '^19.0.0', 'react-dom': 'github:facebook/react' };
    });
    const errors = checkPolicy(dir);
    assert.ok(errors.some((e) => e.includes('"react" must be pinned')));
    assert.ok(errors.some((e) => e.includes('"react-dom" must be pinned')));
  });

  it('fails on banned SSR/RSC packages even if someone allow-lists them', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.runtime.next = { justification: 'trying to sneak SSR in' };
    });
    editJson(dir, 'package.json', (p) => {
      p.dependencies = { ...p.dependencies, next: '15.0.0' };
    });
    assert.ok(checkPolicy(dir).some((e) => e.includes('banned package "next"')));
  });

  it('fails on install lifecycle scripts', () => {
    editJson(dir, 'package.json', (p) => {
      p.scripts = { ...p.scripts, postinstall: 'node evil.js' };
    });
    assert.ok(checkPolicy(dir).some((e) => e.includes('lifecycle script "postinstall"')));
  });

  it('fails when the pnpm version is not pinned with a hash', () => {
    editJson(dir, 'package.json', (p) => {
      p.packageManager = 'pnpm@11.28.5';
    });
    assert.ok(checkPolicy(dir).some((e) => e.includes('"packageManager" must pin pnpm')));
  });
});

describe('pnpm and npm settings', () => {
  let dir;
  beforeEach(() => {
    dir = fixture();
  });

  for (const key of ['minimumReleaseAge', 'ignoreScripts', 'strictDepBuilds', 'trustPolicy', 'blockExoticSubdeps']) {
    it(`fails when ${key} is removed`, () => {
      editText(dir, 'pnpm-workspace.yaml', (t) =>
        t
          .split('\n')
          .filter((l) => !l.startsWith(`${key}:`))
          .join('\n'),
      );
      assert.ok(checkPolicy(dir).some((e) => e.includes(`"${key}" must be`)));
    });
  }

  it('fails when the release-age delay is shortened', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace('minimumReleaseAge: 10080', 'minimumReleaseAge: 60'));
    assert.ok(checkPolicy(dir).some((e) => e.includes('"minimumReleaseAge" must be >= 10080')));
  });

  // Only minimumReleaseAgeExclude, as one exact version with an entry, is let in (owner, 2026-12-04); every other way
  // to skip a rule stays refused.
  for (const [key, body] of [
    ['trustPolicyExclude', '\n  - some-package@1.0.0'],
    ['minimumReleaseAgeIgnoreMissingTime', ' true'],
    ['trustLockfile', ' true'],
    ['minimumReleaseAgeExcludePrune', ' true'],
  ]) {
    it(`fails when ${key} is added`, () => {
      editText(dir, 'pnpm-workspace.yaml', (t) => `${t}\n${key}:${body}\n`);
      assert.ok(checkPolicy(dir).some((e) => e.includes(`"${key}" is not on the reviewed settings list`)));
    });
  }

  it('fails when minimumReleaseAgeExclude is a map', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => `${t}\nminimumReleaseAgeExclude:\n  some-package: 'true'\n`);
    assert.ok(checkPolicy(dir).some((e) => e.includes('"minimumReleaseAgeExclude" must be a list of name@x.y.z')));
  });

  it('fails when pnpm-workspace.yaml adds registries', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => `${t}\nregistries:\n  '@playwright': https://attacker.example/\n`);
    assert.ok(checkPolicy(dir).some((e) => e.includes('"registries" is not on the reviewed settings list')));
  });

  it('fails on a scoped registry override in .npmrc', () => {
    editText(dir, '.npmrc', (t) => `${t}@playwright:registry=https://attacker.example/\n`);
    assert.ok(checkPolicy(dir).some((e) => e.includes('.npmrc: "@playwright:registry" is not allowed')));
  });

  it('fails on auth tokens, custom CAs or disabled TLS checks in .npmrc', () => {
    editText(dir, '.npmrc', (t) => `${t}//registry.npmjs.org/:_authToken=abc\nstrict-ssl=false\ncafile=/tmp/ca.pem\n`);
    const errors = checkPolicy(dir);
    for (const key of ['//registry.npmjs.org/:_authToken', 'strict-ssl', 'cafile']) {
      assert.ok(
        errors.some((e) => e.includes(`.npmrc: "${key}" is not allowed`)),
        key,
      );
    }
  });

  it('fails when engine-strict is turned off in .npmrc', () => {
    editText(dir, '.npmrc', (t) => t.replace('engine-strict=true', 'engine-strict=false'));
    assert.ok(checkPolicy(dir).some((e) => e.includes('.npmrc: "engine-strict" must be "true"')));
  });

  it('fails when a build script is approved without an allow-list entry', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace('allowBuilds: {}', 'allowBuilds:\n  esbuild: true'));
    assert.ok(checkPolicy(dir).some((e) => e.includes('build scripts for "esbuild" are allowed but not approved')));
  });

  it('accepts an explicitly denied build script', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace('allowBuilds: {}', 'allowBuilds:\n  esbuild: false'));
    // Not about review dates, which the committed entries only keep for 30 days.
    assert.deepEqual(checkPolicy(dir, { reviewDates: false }), []);
  });

  it('fails when .npmrc stops ignoring scripts', () => {
    editText(dir, '.npmrc', (t) => t.replace('ignore-scripts=true', 'ignore-scripts=false'));
    assert.ok(checkPolicy(dir).some((e) => e.includes('.npmrc: "ignore-scripts"')));
  });
});

describe('overrides', () => {
  // The committed files may hold an override (one goes when its removal condition holds), so each test starts from one
  // of its own: for the first package the lockfile holds at one plain version that they don't already override,
  // in pnpm-workspace.yaml, in the lockfile's "overrides" and as a reviewed entry due in 20 days, at a fixed time.
  const now = new Date('2026-11-20T12:00:00Z');
  const reviewBy = dayOf(new Date(now.getTime() + 20 * DAY));
  let dir;
  let pkg;
  let version;
  let line;
  beforeEach(() => {
    dir = fixture();
    const committed = JSON.parse(readFileSync(join(dir, 'dependency-allowlist.json'), 'utf8')).overrides ?? {};
    ({ name: pkg, version } = lockedPackage(dir, { except: Object.keys(committed) }));
    settle(dir, now);
    line = `  ${yamlText(pkg)}: ${version}`;
    editText(dir, 'pnpm-workspace.yaml', (t) =>
      /^overrides:[ \t]*\n/m.test(t)
        ? t.replace(/^(overrides:[ \t]*\n)/m, `$1${line}\n`)
        : `${t.trimEnd()}\n\noverrides:\n${line}\n`,
    );
    editText(dir, 'pnpm-lock.yaml', (t) =>
      /^overrides:\n/m.test(t)
        ? t.replace(/^(overrides:\n)/m, `$1${line}\n`)
        : t.replace(/^importers:/m, `overrides:\n${line}\n\nimporters:`),
    );
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.overrides = {
        ...a.overrides,
        [pkg]: {
          version,
          reviewBy,
          justification: 'An override for the tests of the rules.',
          remove: 'When these tests no longer need one.',
        },
      };
    });
  });
  const mine = (errors) => errors.filter((e) => e.includes(`override "${pkg}"`));

  it('passes as built', () => {
    assert.deepEqual(checkPolicy(dir, { now }), []);
  });

  it('fails when an override is not allow-listed', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(line, `${line}\n  ${yamlText(pkg)}-unlisted: 19.0.0`));
    assert.ok(
      checkPolicy(dir, { now }).some((e) =>
        e.includes(`override "${pkg}-unlisted" is not in dependency-allowlist.json "overrides"`),
      ),
    );
  });

  it('fails when an override is not the exact version the allow-list names', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(line, `  ${yamlText(pkg)}: ^${version}`));
    assert.ok(checkPolicy(dir, { now }).some((e) => e.includes(`override "${pkg}" must be the exact version`)));
  });

  it('fails on an override with a selector', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(line, `  some>${pkg}: ${version}`));
    assert.ok(checkPolicy(dir, { now }).some((e) => e.includes(`override "some>${pkg}" is not in`)));
  });

  it('fails when an allow-listed override is no longer in pnpm-workspace.yaml', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(`${line}\n`, ''));
    assert.ok(checkPolicy(dir, { now }).some((e) => e.includes(`override "${pkg}" isn't in pnpm-workspace.yaml`)));
  });

  it('fails when an override has no reason or no removal condition', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      delete a.overrides[pkg].remove;
      a.overrides[pkg].justification = '';
    });
    const errors = checkPolicy(dir, { now });
    assert.ok(errors.some((e) => e.includes(`override "${pkg}" needs "remove"`)));
    assert.ok(errors.some((e) => e.includes(`override "${pkg}" needs "justification"`)));
  });

  it('fails when the lockfile forces something else', () => {
    editText(dir, 'pnpm-lock.yaml', (t) => t.replace(`overrides:\n${line}`, `overrides:\n  ${yamlText(pkg)}: 0.0.1`));
    assert.ok(checkPolicy(dir, { now }).some((e) => e.includes('its "overrides" differ from pnpm-workspace.yaml')));
  });

  it('fails on a banned package even as an allow-listed override', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.overrides.next = {
        version: '15.0.0',
        reviewBy,
        justification: 'A test of the ban',
        remove: 'A test of the ban',
      };
    });
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(line, `${line}\n  next: 15.0.0`));
    assert.ok(checkPolicy(dir, { now }).some((e) => e.includes('Next.js')));
  });

  it('fails when the review date is missing, or not a real day', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      delete a.overrides[pkg].reviewBy;
    });
    assert.ok(mine(checkPolicy(dir, { now })).some((e) => e.includes('needs "reviewBy", a date (YYYY-MM-DD)')));
    // A day that doesn't exist is no date, even where it would sort inside the window.
    for (const bad of ['2026-11-31', '2026-12-00', '2026-02-29', '2026-13-01', '2026-12-1', 20261210]) {
      editJson(dir, 'dependency-allowlist.json', (a) => {
        a.overrides[pkg].reviewBy = bad;
      });
      assert.ok(
        mine(checkPolicy(dir, { now })).some((e) => e.includes('needs "reviewBy", a date (YYYY-MM-DD)')),
        String(bad),
      );
    }
  });

  it('fails once the review date has passed, unless run as the image build does', () => {
    const day = (offset) => new Date(Date.parse(`${reviewBy}T12:00:00Z`) + offset * DAY);
    assert.deepEqual(mine(checkPolicy(dir, { now: day(0) })), []);
    assert.ok(
      mine(checkPolicy(dir, { now: day(1) })).some((e) =>
        e.includes(`was to be reviewed by ${reviewBy}; check that its removal condition does not already hold`),
      ),
    );
    assert.deepEqual(mine(checkPolicy(dir, { now: day(1), reviewDates: false })), []);
  });

  it('fails on a review date more than 30 days away', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.overrides[pkg].reviewBy = dayOf(new Date(now.getTime() + 31 * DAY));
    });
    assert.ok(mine(checkPolicy(dir, { now })).some((e) => e.includes('more than 30 days away')));
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.overrides[pkg].reviewBy = dayOf(new Date(now.getTime() + 30 * DAY));
    });
    assert.deepEqual(mine(checkPolicy(dir, { now })), []);
  });
});

describe('release-age exceptions', () => {
  // The committed files hold none (the list is empty between security fixes), so each test starts from one as a reviewed
  // entry reads, for the first package the lockfile holds at one plain version, at that version. The time is fixed: an
  // entry ends 7 days after its publish time, and no test reads the clock.
  const released = '2026-11-28T18:48:48.179Z';
  const releasedAt = Date.parse(released);
  const now = new Date(releasedAt + DAY);
  const ends = new Date(releasedAt + 7 * DAY);
  const entry = () => ({
    advisories: ['GHSA-fc5q-39xc-vjpf'],
    released,
    justification: 'For the tests of the rules.',
    approvedBy: 'The tests.',
  });
  let dir;
  let pkg;
  let version;
  let key;
  const setUp = (found) => {
    ({ name: pkg, version } = found);
    key = `${pkg}@${version}`;
    editText(dir, 'pnpm-workspace.yaml', (t) => `${t.trimEnd()}\n\nminimumReleaseAgeExclude:\n  - ${yamlText(key)}\n`);
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.releaseAgeExceptions = { [key]: entry() };
    });
  };
  /** Adds list items after the one set up, quoted, so that no spelling is read as anything else. */
  const addItems = (...items) =>
    editText(dir, 'pnpm-workspace.yaml', (t) => `${t.trimEnd()}\n${items.map((i) => `  - '${i}'`).join('\n')}\n`);
  beforeEach(() => {
    dir = fixture();
    settle(dir, now);
    setUp(lockedPackage(dir));
  });

  it('passes as built', () => {
    assert.deepEqual(checkPolicy(dir, { now }), []);
  });

  it('passes for a scoped package', () => {
    dir = fixture();
    settle(dir, now);
    setUp(lockedPackage(dir, { scoped: true }));
    assert.ok(pkg.startsWith('@'));
    assert.deepEqual(checkPolicy(dir, { now }), []);
  });

  it('fails when the list holds a version with no entry', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.releaseAgeExceptions = {};
    });
    const errors = checkPolicy(dir, { now });
    assert.ok(
      errors.some((e) =>
        e.includes(`minimumReleaseAgeExclude "${key}" is not in dependency-allowlist.json "releaseAgeExceptions"`),
      ),
      errors.join('\n'),
    );
  });

  it('fails when an entry has no line in the list', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(`  - ${yamlText(key)}\n`, ''));
    const errors = checkPolicy(dir, { now });
    assert.ok(
      errors.some((e) => e.includes(`release-age exception "${key}" isn't in pnpm-workspace.yaml`)),
      errors.join('\n'),
    );
  });

  it('fails on a range, a name, a name pattern or a prerelease in the list', () => {
    for (const bad of [
      `${pkg}@^${version}`,
      `${pkg}@>=${version}`,
      pkg,
      `${pkg}*`,
      `${pkg}*@${version}`,
      `${pkg}@${version}-rc.1`,
    ]) {
      editText(dir, 'pnpm-workspace.yaml', (t) => `${t.trimEnd()}\n  - '${bad}'\n`);
      const errors = checkPolicy(dir, { now });
      assert.ok(
        errors.some((e) => e.includes(`minimumReleaseAgeExclude "${bad}" must be one exact version, name@x.y.z`)),
        `${bad}\n${errors.join('\n')}`,
      );
      editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(`  - '${bad}'\n`, ''));
    }
    assert.deepEqual(checkPolicy(dir, { now }), []);
  });

  it('fails on an entry that is not one exact version', () => {
    for (const bad of [`${pkg}@^${version}`, pkg, `${pkg}@${version}-rc.1`]) {
      editText(dir, 'pnpm-workspace.yaml', (t) => `${t.trimEnd()}\n  - '${bad}'\n`);
      editJson(dir, 'dependency-allowlist.json', (a) => {
        a.releaseAgeExceptions[bad] = entry();
      });
      const errors = checkPolicy(dir, { now });
      assert.ok(
        errors.some((e) => e.includes(`release-age exception "${bad}" must be one exact version, name@x.y.z`)),
        `${bad}\n${errors.join('\n')}`,
      );
    }
  });

  it('fails when a version is listed twice', () => {
    addItems(key);
    const errors = checkPolicy(dir, { now });
    assert.deepEqual(errors, [
      `pnpm-workspace.yaml: minimumReleaseAgeExclude "${key}" is listed more than once; keep one line`,
    ]);
  });

  it('fails on an extra version in the list that has no entry', () => {
    addItems(`${pkg}-unlisted@1.0.0`);
    const errors = checkPolicy(dir, { now });
    assert.ok(
      errors.some((e) =>
        e.includes(`minimumReleaseAgeExclude "${pkg}-unlisted@1.0.0" is not in dependency-allowlist.json`),
      ),
      errors.join('\n'),
    );
  });

  it('fails once the version is 7 days old, unless run as the image build does', () => {
    const at = (offset) => new Date(ends.getTime() + offset);
    assert.deepEqual(checkPolicy(dir, { now: at(-1) }), []);
    for (const late of [at(0), at(60_000)]) {
      assert.ok(
        checkPolicy(dir, { now: late }).some((e) =>
          e.includes(
            `release-age exception "${key}" ended at ${ends.toISOString()}, when the version passed the 7-day rule`,
          ),
        ),
      );
      assert.deepEqual(checkPolicy(dir, { now: late, reviewDates: false }), []);
    }
  });

  it('fails when the lockfile no longer holds that version', () => {
    editText(dir, 'pnpm-lock.yaml', (t) => t.replaceAll(`${pkg}@${version}`, `${pkg}@99.0.0`));
    const errors = checkPolicy(dir, { now });
    assert.ok(
      errors.some((e) => e.includes(`release-age exception "${key}" is not in pnpm-lock.yaml; remove the entry`)),
      errors.join('\n'),
    );
  });

  it('fails when the entry and its line name a version the lockfile does not have, or a package it does not have', () => {
    for (const other of [`${pkg}@99.0.0`, `${pkg}-absent@${version}`]) {
      editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(yamlText(key), yamlText(other)));
      editJson(dir, 'dependency-allowlist.json', (a) => {
        a.releaseAgeExceptions = { [other]: entry() };
      });
      key = other;
      const errors = checkPolicy(dir, { now });
      assert.ok(
        errors.some((e) => e.includes(`release-age exception "${other}" is not in pnpm-lock.yaml; remove the entry`)),
        errors.join('\n'),
      );
    }
  });

  for (const [name, mutate, expected] of [
    ['an empty advisory list', (e) => ({ ...e, advisories: [] }), 'needs "advisories"'],
    ['no advisories', (e) => ({ ...e, advisories: undefined }), 'needs "advisories"'],
    ['an advisory that is a bare string', (e) => ({ ...e, advisories: 'GHSA-fc5q-39xc-vjpf' }), 'needs "advisories"'],
    [
      'an ID that is not a GitHub advisory ID',
      (e) => ({ ...e, advisories: ['CVE-2026-112366'] }),
      'needs "advisories"',
    ],
    ['no publish time', (e) => ({ ...e, released: undefined }), 'needs "released"'],
    ['a publish time that is a date only', (e) => ({ ...e, released: '2026-11-28' }), 'needs "released"'],
    ['a publish time with no zone', (e) => ({ ...e, released: '2026-11-28T18:48:48' }), 'needs "released"'],
    ['a publish time that is not a moment', (e) => ({ ...e, released: '2026-13-45T00:00:00Z' }), 'needs "released"'],
    ['a publish time that is a number', (e) => ({ ...e, released: releasedAt }), 'needs "released"'],
    ['no reason', (e) => ({ ...e, justification: undefined }), 'needs "justification"'],
    ['a reason too short to be one', (e) => ({ ...e, justification: 'because' }), 'needs "justification"'],
    ['no approval', (e) => ({ ...e, approvedBy: undefined }), 'needs "approvedBy"'],
    ['an empty approval', (e) => ({ ...e, approvedBy: '  ' }), 'needs "approvedBy"'],
  ]) {
    it(`fails on ${name}`, () => {
      editJson(dir, 'dependency-allowlist.json', (a) => {
        a.releaseAgeExceptions[key] = mutate(a.releaseAgeExceptions[key]);
      });
      const errors = checkPolicy(dir, { now });
      assert.ok(
        errors.some((e) => e.includes(`release-age exception "${key}" ${expected}`)),
        errors.join('\n'),
      );
    });
  }

  it('fails on a publish time in the future', () => {
    const errors = checkPolicy(dir, { now: new Date(releasedAt - 60_000) });
    assert.ok(
      errors.some((e) => e.includes(`release-age exception "${key}" has a publish time in the future`)),
      errors.join('\n'),
    );
    assert.ok(!checkPolicy(dir, { now: new Date(releasedAt) }).some((e) => e.includes('in the future')));
  });

  it('accepts a publish time without milliseconds', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.releaseAgeExceptions[key].released = '2026-11-28T18:48:48Z';
    });
    assert.deepEqual(checkPolicy(dir, { now }), []);
  });

  it('passes for a name with capitals and "~", as npm\'s older names have', () => {
    // Simulates such a package: a transitive one of the lockfile, renamed in the copy's lockfile and exception.
    const { dependencies = {}, devDependencies = {} } = JSON.parse(readFileSync(join(dir, 'package.json'), 'utf8'));
    dir = fixture();
    settle(dir, now);
    const found = lockedPackage(dir, { except: [...Object.keys(dependencies), ...Object.keys(devDependencies)] });
    const legacy = `${found.name[0].toUpperCase()}${found.name.slice(1)}~legacy`;
    const literal = (text) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    const [name, version] = [literal(found.name), literal(found.version)];
    // Its keys ("name@x.y.z", quoted or not) and its dependents' lines ("name: x.y.z"), never part of another name.
    editText(dir, 'pnpm-lock.yaml', (t) =>
      t
        .replace(new RegExp(`(?<![\\w@/.~-])${name}@${version}(?![\\w.])`, 'g'), `${legacy}@${found.version}`)
        .replace(new RegExp(`^(\\s+)${name}: ${version}$`, 'gm'), `$1${legacy}: ${found.version}`),
    );
    setUp({ name: legacy, version: found.version });
    assert.deepEqual(checkPolicy(dir, { now }), []);
  });

  it('reads names with "(", ")", "\'", "!", "*" or a leading "~" as no exact version', () => {
    for (const bad of ['a(b)@1.0.0', "a'b@1.0.0", 'a!b@1.0.0', 'a*b@1.0.0', '~ab@1.0.0', '@Scope/ab@1.0.0']) {
      assert.ok(!EXACT_PACKAGE_VERSION.test(bad), bad);
    }
    for (const good of ['JSONStream@1.3.5', 'a~b@1.0.0', '@scope/Ab@1.0.0']) {
      assert.ok(EXACT_PACKAGE_VERSION.test(good), good);
    }
  });

  it('fails on a banned package', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(`  - ${yamlText(key)}\n`, '  - next@15.0.0\n'));
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.releaseAgeExceptions = { 'next@15.0.0': entry() };
    });
    assert.ok(checkPolicy(dir, { now }).some((e) => e.includes('releaseAgeExceptions: banned package "next"')));
  });
});

describe('audit exceptions', () => {
  let dir;
  const ignored = '    - GHSA-fc5q-39xc-vjpf';
  // The committed files hold no exception (picomatch's went on 2026-12-03, after GitHub withdrew its advisory), so each
  // test starts from one as a reviewed entry reads, due for review within the 30 days the check allows. It is for the
  // first package the lockfile holds at exactly one version that the rule accepts (x.y.z, no prerelease), at that
  // version, so neither an update nor the shape of any one package changes what these tests check.
  let pkg;
  let locked;
  beforeEach(() => {
    dir = fixture();
    const { versions } = parseLockfile(readFileSync(join(dir, 'pnpm-lock.yaml'), 'utf8'));
    const single = [...versions].find(([, held]) => held.size === 1 && EXACT_VERSION.test([...held][0]));
    assert.ok(single, 'the lockfile holds no package at exactly one plain version');
    pkg = single[0];
    [locked] = single[1];
    editText(dir, 'pnpm-workspace.yaml', (t) => `${t.trimEnd()}\n\nauditConfig:\n  ignoreGhsas:\n${ignored}\n`);
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.auditIgnores['GHSA-fc5q-39xc-vjpf'] = {
        package: pkg,
        version: locked,
        reviewBy: new Date(Date.now() + 20 * 86_400_000).toISOString().slice(0, 10),
        justification: 'An exception for the tests of the rules.',
        remove: 'When these tests no longer need one.',
        approvedBy: 'The tests.',
      };
    });
  });

  it('fails when an advisory is ignored without an allow-list entry', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(ignored, `${ignored}\n    - GHSA-g3hv-75wg-m249`));
    assert.ok(
      checkPolicy(dir).some((e) =>
        e.includes('audit exception "GHSA-g3hv-75wg-m249" is not in dependency-allowlist.json "auditIgnores"'),
      ),
    );
  });

  it('fails when an allow-listed exception is no longer ignored', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) => t.replace(`\n${ignored}`, ''));
    assert.ok(
      checkPolicy(dir).some((e) =>
        e.includes('"GHSA-fc5q-39xc-vjpf" isn\'t in pnpm-workspace.yaml auditConfig.ignoreGhsas'),
      ),
    );
  });

  it('fails when an exception has no reason or no removal condition', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      delete a.auditIgnores['GHSA-fc5q-39xc-vjpf'].remove;
      a.auditIgnores['GHSA-fc5q-39xc-vjpf'].justification = '';
    });
    const errors = checkPolicy(dir);
    assert.ok(errors.some((e) => e.includes('"GHSA-fc5q-39xc-vjpf" needs "remove"')));
    assert.ok(errors.some((e) => e.includes('"GHSA-fc5q-39xc-vjpf" needs "justification"')));
  });

  it('fails on an ID that is not a GitHub advisory ID', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.auditIgnores['CVE-2026-112366'] = a.auditIgnores['GHSA-fc5q-39xc-vjpf'];
    });
    assert.ok(checkPolicy(dir).some((e) => e.includes('"CVE-2026-112366" must be a GitHub advisory ID')));
  });

  it('fails once the lockfile holds the package at another version', () => {
    editText(dir, 'pnpm-lock.yaml', (t) => t.replaceAll(`${pkg}@${locked}`, `${pkg}@99.0.0`));
    assert.ok(
      checkPolicy(dir).some((e) =>
        e.includes(
          `is for ${pkg} ${locked}, but the lockfile has 99.0.0; re-check the advisory, then remove or update the entry`,
        ),
      ),
    );
  });

  it('fails when the entry names a version or a package the lockfile does not have', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.auditIgnores['GHSA-fc5q-39xc-vjpf'].version = '0.0.1';
    });
    assert.ok(checkPolicy(dir).some((e) => e.includes(`is for ${pkg} 0.0.1, but the lockfile has ${locked}`)));
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.auditIgnores['GHSA-fc5q-39xc-vjpf'].package = 'left-pad';
    });
    assert.ok(checkPolicy(dir).some((e) => e.includes('is for left-pad 0.0.1, but the lockfile has none')));
  });

  it('fails once the review date has passed, and on a date more than 30 days away or missing', () => {
    const reviewBy = JSON.parse(readFileSync(join(dir, 'dependency-allowlist.json'), 'utf8')).auditIgnores[
      'GHSA-fc5q-39xc-vjpf'
    ].reviewBy;
    const day = (offset) => new Date(Date.parse(`${reviewBy}T12:00:00Z`) + offset * 86_400_000);
    assert.ok(!checkPolicy(dir, { now: day(0) }).some((e) => e.includes('reviewed by')));
    assert.ok(
      checkPolicy(dir, { now: day(1) }).some((e) =>
        e.includes(`"GHSA-fc5q-39xc-vjpf" was to be reviewed by ${reviewBy}; re-check the advisory`),
      ),
    );
    // The image build alone skips the passed date, so an image still builds after it.
    assert.ok(!checkPolicy(dir, { now: day(1), reviewDates: false }).some((e) => e.includes('reviewed by')));
    assert.ok(checkPolicy(dir, { now: day(-31) }).some((e) => e.includes('more than 30 days away')));
    editJson(dir, 'dependency-allowlist.json', (a) => {
      delete a.auditIgnores['GHSA-fc5q-39xc-vjpf'].reviewBy;
    });
    assert.ok(checkPolicy(dir).some((e) => e.includes('"GHSA-fc5q-39xc-vjpf" needs "reviewBy"')));
    // A day that doesn't exist is no date, even where it would sort inside the window.
    for (const bad of ['2026-11-31', '2026-12-00', '2026-02-29', '2026-13-01', '2026-12-1']) {
      editJson(dir, 'dependency-allowlist.json', (a) => {
        a.auditIgnores['GHSA-fc5q-39xc-vjpf'].reviewBy = bad;
      });
      assert.ok(
        checkPolicy(dir, { now: new Date('2026-11-20T12:00:00Z') }).some((e) =>
          e.includes('"GHSA-fc5q-39xc-vjpf" needs "reviewBy", a date (YYYY-MM-DD)'),
        ),
        bad,
      );
    }
  });

  it('fails on a passed review date, unless run as the image build does', () => {
    editJson(dir, 'dependency-allowlist.json', (a) => {
      a.auditIgnores['GHSA-fc5q-39xc-vjpf'].reviewBy = '2026-01-05';
    });
    const run = (...flags) =>
      spawnSync(process.execPath, [join(webDir, 'scripts', 'check-dependency-policy.mjs'), dir, ...flags], {
        encoding: 'utf8',
      });
    const standard = run();
    assert.equal(standard.status, 1);
    assert.match(standard.stderr, /was to be reviewed by 2026-01-05/);
    assert.equal(run('--skip-review-dates').status, 0);
  });

  it('fails on any other audit setting', () => {
    editText(dir, 'pnpm-workspace.yaml', (t) =>
      t.replace('auditConfig:\n', 'auditConfig:\n  ignoreCves:\n    - CVE-2026-112366\n'),
    );
    assert.ok(checkPolicy(dir).some((e) => e.includes('auditConfig may hold only "ignoreGhsas"')));
  });
});

describe('lockfile', () => {
  const lockPath = join(webDir, 'pnpm-lock.yaml');
  const committed = readFileSync(lockPath, 'utf8');

  it('parses the committed lockfile without errors and sees every package', () => {
    const { errors, names } = parseLockfile(committed);
    assert.deepEqual(errors, []);
    for (const name of ['react', 'react-dom', 'vite', '@playwright/test', 'rolldown']) assert.ok(names.has(name), name);
  });

  it('extracts scoped and unscoped package names', () => {
    assert.equal(nameFromLockKey('@types/react@19.0.0'), '@types/react');
    assert.equal(nameFromLockKey('react-dom@19.0.0(react@19.0.0)'), 'react-dom');
  });

  // Each case is a spelling YAML (and pnpm) would accept but that is not canonical, or a
  // payload hidden in a canonical-looking file. All must fail rather than be read differently.
  for (const [name, mutate, expected] of [
    ['quoted section keys', (t) => t.replace('\npackages:', "\n'packages':"), 'quoted key "packages"'],
    [
      're-indented entries',
      (t) => t.replace("\n  '@cacheable/memory@2.2.0':", "\n   '@cacheable/memory@2.2.0':"),
      'odd indentation',
    ],
    [
      'an entry nested under another',
      (t) => t.replace('\n  acorn@8.19.0: {}', '\n    acorn@8.19.0: {}'),
      'unexpected key',
    ],
    [
      'an extra top-level key',
      (t) => `${t}\npatchedDependencies:\n  react: patches/react.patch\n`,
      'unexpected key "patchedDependencies"',
    ],
    [
      'a duplicate key',
      (t) => t.replace('\n  acorn@8.19.0: {}', '\n  acorn@8.19.0: {}\n  acorn@8.19.0: {}'),
      'duplicate key',
    ],
    [
      'anchors and aliases',
      (t) => t.replace('autoInstallPeers: true', 'autoInstallPeers: &x true'),
      'must be true or false',
    ],
    ['a second YAML document', (t) => `${t}\n---\npackages: {}\n`, 'not a canonical'],
    ['tabs', (t) => t.replace('  autoInstallPeers', '\tautoInstallPeers'), 'tabs'],
    [
      'a flow-style packages section',
      (t) => t.replace('\npackages:\n', '\npackages: {next@15.0.0: {}}\n'),
      'must be a block',
    ],
    [
      'a quoted resolution key pointing at a tarball',
      (t) =>
        t.replace(
          /\n {4}resolution: \{integrity: (sha512-[^}]+)\}/,
          "\n    'resolution': {tarball: https://attacker.example/pkg.tgz, integrity: $1}",
        ),
      'quoted key "resolution"',
    ],
    [
      'a tarball next to the integrity',
      (t) =>
        t.replace(
          /\n {4}resolution: \{integrity: (sha512-[^}]+)\}/,
          '\n    resolution: {integrity: $1, tarball: https://attacker.example/x.tgz}',
        ),
      'canonical registry resolution',
    ],
    [
      'a double-quoted, escaped package key',
      (t) => t.replace("\n  '@cacheable/memory@2.2.0':", '\n  "\\x6eext@15.0.0":'),
      'not a canonical',
    ],
    ['a protocol in a version', (t) => t.replace(/(\n {8}version: )19\.3\.0/, '$1link:../evil'), 'plain version'],
    [
      'an unknown package field',
      (t) => t.replace('\n    hasBin: true', '\n    hasBin: true\n    postinstall: evil'),
      'unexpected key "postinstall"',
    ],
  ]) {
    it(`fails on ${name}`, () => {
      const dir = fixture();
      editText(dir, 'pnpm-lock.yaml', mutate);
      const errors = checkPolicy(dir);
      assert.ok(
        errors.some((e) => e.includes(expected)),
        errors.join('\n'),
      );
    });
  }

  it('fails on banned packages anywhere in the lockfile, including aliases and peer names', () => {
    const dir = fixture();
    editText(dir, 'pnpm-lock.yaml', (t) =>
      t
        .replace('\n  acorn@8.19.0: {}', '\n  acorn@8.19.0:\n    dependencies:\n      innocent: next@15.0.0')
        .replace('\nsnapshots:\n', "\nsnapshots:\n\n  '@remix-run/node@2.0.0': {}\n"),
    );
    const errors = checkPolicy(dir);
    assert.ok(
      errors.some((e) => e.includes('banned package "next"')),
      errors.join('\n'),
    );
    assert.ok(
      errors.some((e) => e.includes('banned package "@remix-run/node"')),
      errors.join('\n'),
    );
  });
});

describe('workspace yaml reader', () => {
  it('reads scalars, block maps and empty maps', () => {
    const { settings, errors } = parseWorkspaceYaml(
      "# c\nminimumReleaseAge: 10080 # seven days\nallowBuilds:\n  esbuild: false\nsavePrefix: ''\nempty: {}\n",
    );
    assert.deepEqual(errors, []);
    assert.equal(settings.minimumReleaseAge, '10080');
    assert.deepEqual(settings.allowBuilds, { esbuild: 'false' });
    assert.equal(settings.savePrefix, '');
    assert.deepEqual(settings.empty, {});
  });

  it('reads a list in a block map', () => {
    const { settings, errors } = parseWorkspaceYaml(
      "auditConfig:\n  ignoreGhsas:\n    - GHSA-fc5q-39xc-vjpf\nsavePrefix: ''\n",
    );
    assert.deepEqual(errors, []);
    assert.deepEqual(settings.auditConfig, { ignoreGhsas: ['GHSA-fc5q-39xc-vjpf'] });
    assert.equal(settings.savePrefix, '');
  });

  it('reads a top-level list under a key with no value, quoted items too', () => {
    const { settings, errors } = parseWorkspaceYaml(
      "minimumReleaseAgeExclude:\n  - one-package@1.0.0\n  - '@scope/two-package@2.0.0' # why\nsavePrefix: ''\n",
    );
    assert.deepEqual(errors, []);
    assert.deepEqual(settings.minimumReleaseAgeExclude, ['one-package@1.0.0', '@scope/two-package@2.0.0']);
    assert.equal(settings.savePrefix, '');
  });

  it('reports list items under a setting that holds a map', () => {
    for (const key of ['overrides', 'auditConfig', 'allowBuilds']) {
      const { settings, errors } = parseWorkspaceYaml(`${key}:\n  - react@19.0.0\nsavePrefix: ''\n`);
      assert.ok(
        errors.some((e) => e.includes('unsupported structure near "- react@19.0.0"')),
        `${key}\n${errors.join('\n')}`,
      );
      assert.ok(!Array.isArray(settings[key]), key);
    }
  });

  it('reports a list under a key of a map other than auditConfig', () => {
    for (const text of ['allowBuilds:\n  esbuild:\n    - x\n', 'overrides:\n  minimatch:\n    - 11.0.9\n']) {
      const { settings, errors } = parseWorkspaceYaml(`${text}savePrefix: ''\n`);
      assert.ok(
        errors.some((e) => e.includes('unsupported structure')),
        `${text}\n${errors.join('\n')}`,
      );
      assert.ok(!Object.values(settings).some((v) => Object.values(v ?? {}).some(Array.isArray)), text);
    }
  });

  it('reports a "__proto__" key in any map, which would set its prototype instead', () => {
    for (const text of [
      'auditConfig:\n  __proto__:\n    - GHSA-fc5q-39xc-vjpf\n',
      "auditConfig:\n  '__proto__':\n    - GHSA-fc5q-39xc-vjpf\n",
      'overrides:\n  __proto__: 1.0.0\n',
      'allowBuilds:\n  __proto__: true\n',
    ]) {
      const { settings, errors } = parseWorkspaceYaml(`${text}savePrefix: ''\n`);
      assert.ok(
        errors.some((e) => e.includes('unsupported key "__proto__"')),
        `${text}\n${errors.join('\n')}`,
      );
      const map = settings[Object.keys(settings)[0]];
      assert.equal(Object.getPrototypeOf(map), Object.prototype, text);
      assert.equal(settings.savePrefix, '', text);
    }
  });

  it('reports a map entry after list items', () => {
    const { errors } = parseWorkspaceYaml('minimumReleaseAgeExclude:\n  - one-package@1.0.0\n  other: true\n');
    assert.ok(errors.some((e) => e.includes('unsupported structure')));
  });
});
