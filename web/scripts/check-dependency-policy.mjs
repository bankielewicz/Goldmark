#!/usr/bin/env node
// Dependency policy check for the Goldmark SPA (PRD NFR-SEC-9, DEC-011).
//
// Runs with plain Node.js and no dependencies, so CI can run it BEFORE any
// package is installed. It fails when:
//   - a direct dependency is not in dependency-allowlist.json (or is in the
//     wrong section, or is not pinned to an exact registry version);
//   - a banned SSR/RSC package appears in package.json or pnpm-lock.yaml;
//   - a lockfile entry resolves from anywhere other than the registry;
//   - a pnpm/npm supply-chain setting is missing or weakened, or any setting
//     outside the reviewed allow-lists appears (e.g. a scoped registry);
//   - an override forces a package that dependency-allowlist.json doesn't list
//     under "overrides", or to another version than the exact one listed there,
//     or its entry lacks a reason or a removal condition, or its review date is
//     missing, not a real day, more than 30 days away or past (the image build
//     alone skips the last, with --skip-review-dates);
//   - an audit exception ("auditIgnores") lacks a reason or a removal condition,
//     its review date is missing, not a real day, more than 30 days away or past
//     (the image build alone skips the last), or the lockfile no longer holds
//     its package at exactly the version listed;
//   - a release-age exception (minimumReleaseAgeExclude, "releaseAgeExceptions")
//     is not one exact version (name@x.y.z), lacks its other half (the line in
//     pnpm-workspace.yaml or the entry with its advisories, publish time and
//     reason), has a publish time that is missing or in the future, has ended
//     (its version is 7 days old; the image build alone skips that), or names a
//     version the lockfile does not hold;
//   - package.json declares install lifecycle scripts.
//
// Usage: node scripts/check-dependency-policy.mjs [webDir] [--skip-review-dates]

import { existsSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

/** Packages that must never appear anywhere in the dependency tree (D1). */
export const FORBIDDEN = [
  { test: (n) => n === 'next', reason: 'Next.js (SSR/RSC framework) is banned by D1 / NFR-SEC-9' },
  {
    test: (n) => n.startsWith('react-server-dom-'),
    reason: 'React Server Components runtimes are banned by D1 / NFR-SEC-9',
  },
  { test: (n) => n.startsWith('@remix-run/'), reason: 'Remix (SSR) packages are banned by D1 / NFR-SEC-9' },
  {
    test: (n) => n.startsWith('@react-router/'),
    reason: 'React Router framework/server packages are banned; use react-router in library mode (DEC-011)',
  },
  { test: (n) => n === '@vitejs/plugin-rsc', reason: 'The Vite RSC plugin is banned by D1 (DEC-011)' },
];

/** pnpm-workspace.yaml settings that must be present with a compliant value. */
const REQUIRED_PNPM_SETTINGS = {
  minimumReleaseAge: { ok: (v) => Number(v) >= 10080, expect: '>= 10080 (7 days, in minutes)' },
  minimumReleaseAgeStrict: { ok: (v) => v === 'true', expect: 'true' },
  trustPolicy: { ok: (v) => v === 'no-downgrade', expect: 'no-downgrade' },
  blockExoticSubdeps: { ok: (v) => v === 'true', expect: 'true' },
  ignoreScripts: { ok: (v) => v === 'true', expect: 'true' },
  strictDepBuilds: { ok: (v) => v === 'true', expect: 'true' },
  engineStrict: { ok: (v) => v === 'true', expect: 'true' },
};

/**
 * The only settings pnpm-workspace.yaml may contain. Anything else (registries,
 * policy exclusions, dangerouslyAllowAllBuilds, ...) can redirect or weaken
 * installs and must be reviewed by changing this list. "overrides" may only name
 * packages that dependency-allowlist.json lists under "overrides", each at the
 * exact version listed there (owner, 2026-11-05).
 */
const ALLOWED_PNPM_SETTINGS = new Set([
  ...Object.keys(REQUIRED_PNPM_SETTINGS),
  'allowBuilds',
  'savePrefix',
  'overrides',
  'auditConfig',
  'minimumReleaseAgeExclude',
]);

/**
 * The only keys .npmrc may contain, with their required values. Scoped
 * registries ("@scope:registry"), auth tokens, proxies, custom CAs or
 * strict-ssl overrides are rejected: they could point an allow-listed
 * name@version at another source.
 */
const REQUIRED_NPMRC = {
  registry: 'https://registry.npmjs.org/',
  'ignore-scripts': 'true',
};
const ALLOWED_NPMRC = new Map([...Object.entries(REQUIRED_NPMRC), ['engine-strict', 'true']]);

const LIFECYCLE_SCRIPTS = [
  'preinstall',
  'install',
  'postinstall',
  'prepare',
  'preprepare',
  'postprepare',
  'prepublish',
  'prepack',
  'postpack',
];

export const EXACT_VERSION = /^\d+\.\d+\.\d+$/;
/**
 * One exact version that minimumReleaseAgeExclude lets in: name@x.y.z, no range, pattern or prerelease. The name may
 * hold what npm's older names do, capitals and "~" after the first character; not "(", ")", "'", "!" or "*", which
 * the lockfile's keys, the quoting or YAML would read as something else.
 */
export const EXACT_PACKAGE_VERSION = /^((?:@[a-z0-9][a-z0-9._-]*\/)?[A-Za-z0-9][A-Za-z0-9._~-]*)@(\d+\.\d+\.\d+)$/;
/** The names the release-age rules accept, for their error messages. */
const EXACT_PACKAGE_VERSION_TEXT =
  'name@x.y.z, a name of letters, digits and "._~-" (not "~" first) with an optional lowercase @scope/';
/** The top-level settings that hold a list; any other key with list items under it is refused. */
const TOP_LEVEL_LISTS = new Set(['minimumReleaseAgeExclude']);
/**
 * The top-level maps whose keys may hold a list (auditConfig.ignoreGhsas; checkPolicy names any other key of
 * auditConfig). A key with no value in any other map is refused.
 */
const MAPS_OF_LISTS = new Set(['auditConfig']);
/** A registry publish time, as npm gives it: UTC, to the second or the millisecond. */
const RELEASE_TIME = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,3})?Z$/;
/** A GitHub advisory ID, the only kind of ID pnpm audit may ignore (auditConfig.ignoreGhsas). */
export const GHSA_ID = /^GHSA(?:-[23456789cfghjmpqrvwx]{4}){3}$/;
/** A plain package name: an override key with a selector ("a>b", "a@1") is refused. */
const PACKAGE_NAME = /^(?:@[a-z0-9][a-z0-9._-]*\/)?[a-z0-9][a-z0-9._-]*$/;
const PACKAGE_MANAGER_PIN = /^pnpm@\d+\.\d+\.\d+\+sha512\.[0-9a-f]{128}$/;

function stripComment(line) {
  const hash = line.indexOf(' #');
  const cut = line.startsWith('#') ? 0 : hash;
  return (cut >= 0 ? line.slice(0, cut) : line).trimEnd();
}

function unquote(value) {
  const v = value.trim();
  if ((v.startsWith("'") && v.endsWith("'")) || (v.startsWith('"') && v.endsWith('"'))) {
    return v.slice(1, -1);
  }
  return v;
}

/**
 * Minimal reader for the flat pnpm-workspace.yaml we own: top-level scalars, one
 * level of block or empty-inline maps and a top-level list. Anything fancier is reported, so the
 * file stays simple enough for this check to reason about.
 */
export function parseWorkspaceYaml(text) {
  const settings = {};
  const errors = [];
  let currentMap = null;
  // A key in a block map with no value holds a list ("auditConfig: ignoreGhsas: - GHSA-..."), the one nesting read.
  let currentList = null;
  for (const raw of text.split(/\r?\n/)) {
    const line = stripComment(raw);
    if (line.trim() === '') continue;
    const indented = /^\s/.test(line);
    if (indented) {
      // A top-level key with no value may hold a list itself ("minimumReleaseAgeExclude: - name@1.2.3").
      const top = line.match(/^ {2}-\s+(\S+)\s*$/);
      const held = currentMap ? settings[currentMap] : null;
      if (top && held && TOP_LEVEL_LISTS.has(currentMap) && (Array.isArray(held) || Object.keys(held).length === 0)) {
        if (!Array.isArray(held)) settings[currentMap] = [];
        settings[currentMap].push(unquote(top[1]));
        continue;
      }
      const item = line.match(/^\s{4}-\s+(\S+)\s*$/);
      if (item && currentMap && currentList) {
        settings[currentMap][currentList].push(unquote(item[1]));
        continue;
      }
      const m = line.match(/^ {2}(['"]?)([^'":\s][^'":]*)\1:\s*(.*)$/);
      if (!currentMap || !m || Array.isArray(settings[currentMap])) {
        errors.push(`pnpm-workspace.yaml: unsupported structure near "${raw.trim()}"`);
        continue;
      }
      // "__proto__" would set the map's prototype, not a key, so the check would never see it.
      if (m[2] === '__proto__') {
        errors.push(`pnpm-workspace.yaml: unsupported key "__proto__" under "${currentMap}"`);
        currentList = null;
        continue;
      }
      if (m[3] === '') {
        if (!MAPS_OF_LISTS.has(currentMap)) {
          errors.push(`pnpm-workspace.yaml: unsupported structure near "${raw.trim()}"`);
          currentList = null;
          continue;
        }
        settings[currentMap][m[2]] = [];
        currentList = m[2];
      } else {
        settings[currentMap][m[2]] = unquote(m[3]);
        currentList = null;
      }
      continue;
    }
    currentList = null;
    const m = line.match(/^([A-Za-z][A-Za-z0-9]*):\s*(.*)$/);
    if (!m) {
      errors.push(`pnpm-workspace.yaml: unsupported line "${raw.trim()}"`);
      continue;
    }
    const [, key, value] = m;
    if (value === '' || value === '{}') {
      settings[key] = {};
      currentMap = value === '' ? key : null;
    } else {
      settings[key] = unquote(value);
      currentMap = null;
    }
  }
  return { settings, errors };
}

export function parseNpmrc(text) {
  const out = {};
  for (const raw of text.split(/\r?\n/)) {
    const line = raw.trim();
    if (line === '' || line.startsWith('#') || line.startsWith(';')) continue;
    const eq = line.indexOf('=');
    if (eq > 0) out[line.slice(0, eq).trim()] = line.slice(eq + 1).trim();
  }
  return out;
}

/** Package name from a pnpm v9 lockfile key such as "@scope/name@1.2.3(peer@1.0.0)". */
export function nameFromLockKey(key) {
  const at = key.indexOf('@', key.startsWith('@') ? 1 : 0);
  return at > 0 ? key.slice(0, at) : key;
}

/*
 * Lockfile parsing. pnpm-lock.yaml is parsed structurally, but only as the YAML subset
 * pnpm 11 writes (block mappings, block sequences and a few flow forms), and every node
 * is then validated against the lockfile schema. Anything outside it fails the check:
 * unknown sections or keys, duplicate keys, double quotes or escapes, odd or jumping
 * indentation, anchors, aliases, tags, multi-document streams, URLs or protocols in
 * values. A spelling that YAML would treat as equivalent can therefore not hide a
 * package from this check, because it is rejected rather than read differently.
 */

const BARE_KEY = /^[A-Za-z0-9.][A-Za-z0-9._@/+()~-]*$/;
const QUOTED_KEY = /^'([^']+)'$/;
// Plain scalar: no YAML indicator first, and no ':', '#', quotes, brackets, braces, commas,
// anchors, aliases or tags anywhere (so no URLs or protocol specifiers either).
const BARE_SCALAR = /^[^\s\-?:,[\]{}#&*!|>'"%@`][^:#{}[\],&*!'"`]*$/;
const QUOTED_SCALAR = /^'([^':]*)'$/;
const CANONICAL_RESOLUTION = /^\{integrity: sha512-[A-Za-z0-9+/]+={0,2}\}$/;
const FLOW_MAP = /^\{[A-Za-z]+: (?:'[^':]*'|[^':#{}[\],]+)(?:, [A-Za-z]+: (?:'[^':]*'|[^':#{}[\],]+))*\}$/;
const FLOW_LIST = /^\[(?:'[^':]*'|[A-Za-z0-9_-]+)(?:, (?:'[^':]*'|[A-Za-z0-9_-]+))*\]$/;
const BOOLEAN = /^(true|false)$/;

/** Builds a tree of { key, value, children, items, line } nodes; returns structural errors. */
function buildTree(text) {
  const errors = [];
  const root = { key: '', value: null, children: new Map(), items: [], line: 0, depth: -1 };
  const stack = [root];
  text.split('\n').forEach((raw, index) => {
    const line = index + 1;
    const at = `pnpm-lock.yaml line ${line}`;
    if (raw.includes('\r') || raw.includes('\t'))
      return void errors.push(`${at}: tabs and carriage returns are not allowed`);
    if (raw.trim() === '') return;
    const indent = raw.length - raw.trimStart().length;
    if (indent % 2 !== 0) return void errors.push(`${at}: odd indentation`);
    const depth = indent / 2;
    while (stack.length > 1 && stack[stack.length - 1].depth >= depth) stack.pop();
    const parent = stack[stack.length - 1];
    if (depth !== parent.depth + 1) return void errors.push(`${at}: indentation jumps a level`);
    if (parent.value !== null) return void errors.push(`${at}: "${parent.key}" has both a value and children`);
    const body = raw.trim();
    if (body.startsWith('- ')) {
      if (parent.children.size > 0) return void errors.push(`${at}: mixed sequence and mapping under "${parent.key}"`);
      parent.items.push({ value: body.slice(2), line });
      return;
    }
    const match = body.match(/^('[^']*'|[^\s'"]+?):(?: (.*))?$/);
    if (!match) return void errors.push(`${at}: not a canonical "key: value" line`);
    const quoted = match[1].match(QUOTED_KEY);
    if (!quoted && !BARE_KEY.test(match[1])) return void errors.push(`${at}: key ${match[1]} is not canonical`);
    const key = quoted ? quoted[1] : match[1];
    if (quoted && !key.includes('@')) return void errors.push(`${at}: quoted key "${key}" is not canonical`);
    if (parent.items.length > 0) return void errors.push(`${at}: mixed sequence and mapping under "${parent.key}"`);
    if (parent.children.has(key)) return void errors.push(`${at}: duplicate key "${key}"`);
    const node = { key, value: match[2] ?? null, children: new Map(), items: [], line, depth };
    parent.children.set(key, node);
    stack.push(node);
  });
  return { root, errors };
}

/** Parses and validates pnpm-lock.yaml. Returns { errors, names } (all package names seen). */
export function parseLockfile(text) {
  const { root, errors } = buildTree(text);
  const names = new Set();
  const at = (node) => `pnpm-lock.yaml line ${node.line}`;
  const fail = (node, message) => errors.push(`${at(node)}: ${message}`);
  const isScalar = (v) => v !== null && (BARE_SCALAR.test(v) || QUOTED_SCALAR.test(v));
  const expectBlock = (node) => {
    if (node.value !== null && !(node.value === '{}' && node.children.size === 0))
      fail(node, `"${node.key}" must be a block`);
  };
  const onlyKeys = (node, allowed) => {
    for (const child of node.children.values()) {
      if (!allowed.includes(child.key)) fail(child, `unexpected key "${child.key}" under "${node.key}"`);
    }
    if (node.items.length > 0) fail(node, `"${node.key}" must not be a sequence`);
  };
  const addName = (name, node) => {
    if (!name || name.includes(':')) fail(node, `invalid package name "${name}"`);
    else names.add(name);
  };
  // name: version-or-range maps (dependencies, optionalDependencies, peerDependencies)
  const versionMap = (node) => {
    expectBlock(node);
    for (const dep of node.children.values()) {
      addName(dep.key, dep);
      if (!isScalar(dep.value) || dep.children.size > 0) fail(dep, `"${dep.key}" must map to a version or range`);
      const alias = dep.value?.match(/^(@?[^@\s]+)@\d/);
      if (alias) addName(alias[1], dep);
    }
  };

  onlyKeys(root, ['lockfileVersion', 'settings', 'overrides', 'importers', 'packages', 'snapshots']);
  const section = (key) => root.children.get(key);
  if (section('lockfileVersion')?.value !== "'9.0'") errors.push("pnpm-lock.yaml: lockfileVersion must be '9.0'");

  const settings = section('settings');
  if (settings) {
    expectBlock(settings);
    onlyKeys(settings, ['autoInstallPeers', 'excludeLinksFromLockfile']);
    for (const s of settings.children.values())
      if (!BOOLEAN.test(s.value ?? '')) fail(s, `"${s.key}" must be true or false`);
  }

  // pnpm copies pnpm-workspace.yaml's overrides here; checkPolicy compares the two.
  const overrides = {};
  const overridesNode = section('overrides');
  if (overridesNode) {
    expectBlock(overridesNode);
    for (const o of overridesNode.children.values()) {
      if (!PACKAGE_NAME.test(o.key) || !EXACT_VERSION.test(o.value ?? '') || o.children.size > 0)
        fail(o, `override "${o.key}" must be a package name at an exact version`);
      else {
        addName(o.key, o);
        overrides[o.key] = o.value;
      }
    }
  }

  const importers = section('importers');
  if (importers) {
    expectBlock(importers);
    for (const importer of importers.children.values()) {
      if (importer.key !== '.') fail(importer, `unexpected importer "${importer.key}"`);
      expectBlock(importer);
      onlyKeys(importer, ['dependencies', 'devDependencies', 'optionalDependencies']);
      for (const group of importer.children.values()) {
        expectBlock(group);
        for (const dep of group.children.values()) {
          addName(dep.key, dep);
          expectBlock(dep);
          onlyKeys(dep, ['specifier', 'version']);
          for (const field of dep.children.values())
            if (!isScalar(field.value)) fail(field, `"${field.key}" must be a plain version`);
        }
      }
    }
  }

  // Each package's versions, for the audit exceptions' check.
  const versions = new Map();
  const packages = section('packages');
  if (packages) {
    expectBlock(packages);
    for (const entry of packages.children.values()) {
      const name = nameFromLockKey(entry.key);
      addName(name, entry);
      if (!versions.has(name)) versions.set(name, new Set());
      versions.get(name).add(entry.key.slice(name.length + 1));
      expectBlock(entry);
      onlyKeys(entry, [
        'resolution',
        'engines',
        'cpu',
        'os',
        'libc',
        'hasBin',
        'deprecated',
        'peerDependencies',
        'peerDependenciesMeta',
      ]);
      const resolution = entry.children.get('resolution');
      if (!resolution || !CANONICAL_RESOLUTION.test(resolution.value ?? '')) {
        fail(
          entry,
          `package ${entry.key} must have exactly one canonical registry resolution ({integrity: sha512-...})`,
        );
      }
      for (const field of entry.children.values()) {
        const ok = {
          resolution: () => true,
          engines: () => FLOW_MAP.test(field.value ?? ''),
          cpu: () => FLOW_LIST.test(field.value ?? ''),
          os: () => FLOW_LIST.test(field.value ?? ''),
          libc: () => FLOW_LIST.test(field.value ?? ''),
          hasBin: () => field.value === 'true',
          deprecated: () => field.value !== null && /^'[^']*'$|^[^\s'"&*!|>{[]/.test(field.value),
          peerDependencies: () => (versionMap(field), true),
          peerDependenciesMeta: () => {
            expectBlock(field);
            for (const meta of field.children.values()) {
              expectBlock(meta);
              onlyKeys(meta, ['optional']);
              for (const o of meta.children.values())
                if (!BOOLEAN.test(o.value ?? '')) fail(o, '"optional" must be true or false');
            }
            return true;
          },
        }[field.key]?.();
        if (ok === false) fail(field, `"${field.key}" is not in canonical form`);
      }
    }
  }

  const snapshots = section('snapshots');
  if (snapshots) {
    expectBlock(snapshots);
    for (const entry of snapshots.children.values()) {
      addName(nameFromLockKey(entry.key), entry);
      expectBlock(entry);
      onlyKeys(entry, ['dependencies', 'optionalDependencies', 'transitivePeerDependencies', 'optional']);
      for (const field of entry.children.values()) {
        if (field.key === 'dependencies' || field.key === 'optionalDependencies') versionMap(field);
        else if (field.key === 'optional' && field.value !== 'true') fail(field, '"optional" must be true');
        else if (field.key === 'transitivePeerDependencies') {
          if (field.value !== null || field.children.size > 0)
            fail(field, '"transitivePeerDependencies" must be a list');
          for (const item of field.items) {
            if (!BARE_KEY.test(item.value) && !QUOTED_KEY.test(item.value))
              fail(item, 'list item is not a package name');
            else addName(item.value.replace(/^'|'$/g, ''), item);
          }
        }
      }
    }
  }
  return { errors, names, overrides, versions };
}

function readJson(path, errors) {
  try {
    return JSON.parse(readFileSync(path, 'utf8'));
  } catch (err) {
    errors.push(`${path}: cannot read JSON (${err.message})`);
    return null;
  }
}

function checkForbidden(name, where, errors) {
  for (const rule of FORBIDDEN) {
    if (rule.test(name)) errors.push(`${where}: banned package "${name}" — ${rule.reason}`);
  }
}

/** How far ahead an audit exception's or an override's review date may be (owner, 2026-11-18; overrides 2026-12-04). */
export const AUDIT_REVIEW_DAYS = 30;

/**
 * Checks one entry's review date. A fix published on npm doesn't move the lockfile, so each entry is re-checked by a
 * date: past it the check fails (CI's weekly run on main with it) until the entry is removed or given a new date. The
 * image build alone skips that (reviewDates false), so an image, an old commit's included, always builds (owner,
 * 2026-11-18). `what` names the entry in a message, `recheck` says what to look at again.
 */
function checkReviewDate(what, recheck, reviewBy, { now, reviewDates }, errors) {
  const today = now.toISOString().slice(0, 10);
  const latest = new Date(now.getTime() + AUDIT_REVIEW_DAYS * 86_400_000).toISOString().slice(0, 10);
  // A real calendar day: the date read back must be the one written ("2026-11-31" reads back as "2026-12-01").
  const real =
    typeof reviewBy === 'string' &&
    /^\d{4}-\d{2}-\d{2}$/.test(reviewBy) &&
    !Number.isNaN(Date.parse(`${reviewBy}T00:00:00Z`)) &&
    new Date(`${reviewBy}T00:00:00Z`).toISOString().slice(0, 10) === reviewBy;
  if (!real) {
    errors.push(`dependency-allowlist.json: ${what} needs "reviewBy", a date (YYYY-MM-DD)`);
  } else if (reviewDates && reviewBy < today) {
    errors.push(
      `dependency-allowlist.json: ${what} was to be reviewed by ${reviewBy}; ${recheck}, then remove the entry or give it a new date at most ${AUDIT_REVIEW_DAYS} days away`,
    );
  } else if (reviewBy > latest) {
    errors.push(
      `dependency-allowlist.json: ${what} is to be reviewed by ${reviewBy}, more than ${AUDIT_REVIEW_DAYS} days away`,
    );
  }
}

/** Returns a list of policy violations for the web project in `webDir`. */
export function checkPolicy(webDir, { now = new Date(), reviewDates = true } = {}) {
  const errors = [];
  const pkgPath = join(webDir, 'package.json');
  const allowPath = join(webDir, 'dependency-allowlist.json');
  const pkg = readJson(pkgPath, errors);
  const allow = readJson(allowPath, errors);
  if (!pkg || !allow) return errors;

  // --- package.json -------------------------------------------------------
  if (!PACKAGE_MANAGER_PIN.test(pkg.packageManager ?? '')) {
    errors.push('package.json: "packageManager" must pin pnpm to an exact version with a sha512 hash');
  }
  for (const field of ['optionalDependencies', 'peerDependencies', 'bundleDependencies', 'bundledDependencies']) {
    if (pkg[field] && Object.keys(pkg[field]).length > 0) {
      errors.push(`package.json: "${field}" is not allowed (NFR-SEC-9); use dependencies or devDependencies`);
    }
  }
  for (const script of LIFECYCLE_SCRIPTS) {
    if (pkg.scripts?.[script] !== undefined) {
      errors.push(`package.json: lifecycle script "${script}" is not allowed`);
    }
  }
  const sections = [
    ['dependencies', 'runtime'],
    ['devDependencies', 'dev'],
  ];
  for (const [field, allowSection] of sections) {
    for (const [name, spec] of Object.entries(pkg[field] ?? {})) {
      checkForbidden(name, `package.json ${field}`, errors);
      const entry = allow[allowSection]?.[name];
      if (!entry) {
        const other = allowSection === 'runtime' ? 'dev' : 'runtime';
        errors.push(
          allow[other]?.[name]
            ? `package.json: "${name}" is allow-listed as ${other}, not ${allowSection}; move it or update the allow-list in a reviewed PR`
            : `package.json: "${name}" is not in dependency-allowlist.json (${allowSection}); adding a dependency requires a reviewed allow-list entry`,
        );
      } else if (typeof entry.justification !== 'string' || entry.justification.trim().length < 10) {
        errors.push(`dependency-allowlist.json: "${name}" needs a justification`);
      }
      if (!EXACT_VERSION.test(spec)) {
        errors.push(`package.json: "${name}" must be pinned to an exact registry version (found "${spec}")`);
      }
    }
  }
  for (const section of ['runtime', 'dev']) {
    for (const [name, entry] of Object.entries(allow[section] ?? {})) {
      checkForbidden(name, `dependency-allowlist.json ${section}`, errors);
      if (typeof entry?.justification !== 'string' || entry.justification.trim().length < 10) {
        errors.push(`dependency-allowlist.json: "${name}" needs a justification`);
      }
    }
  }
  const allowedOverrides = allow.overrides ?? {};
  for (const [name, entry] of Object.entries(allowedOverrides)) {
    checkForbidden(name, 'dependency-allowlist.json overrides', errors);
    if (!PACKAGE_NAME.test(name)) errors.push(`dependency-allowlist.json: override "${name}" must be a package name`);
    if (!EXACT_VERSION.test(entry?.version ?? '')) {
      errors.push(`dependency-allowlist.json: override "${name}" needs an exact "version"`);
    }
    for (const field of ['justification', 'remove']) {
      if (typeof entry?.[field] !== 'string' || entry[field].trim().length < 10) {
        errors.push(`dependency-allowlist.json: override "${name}" needs "${field}"`);
      }
    }
    // An override holds back Dependabot's security updates of its package, so it is re-checked by a date too.
    checkReviewDate(
      `override "${name}"`,
      'check that its removal condition does not already hold',
      entry?.reviewBy,
      { now, reviewDates },
      errors,
    );
  }

  const auditIgnores = allow.auditIgnores ?? {};
  for (const [id, entry] of Object.entries(auditIgnores)) {
    if (!GHSA_ID.test(id))
      errors.push(`dependency-allowlist.json: audit exception "${id}" must be a GitHub advisory ID`);
    if (!PACKAGE_NAME.test(entry?.package ?? '')) {
      errors.push(`dependency-allowlist.json: audit exception "${id}" needs the "package" it is for`);
    }
    if (!EXACT_VERSION.test(entry?.version ?? '')) {
      errors.push(`dependency-allowlist.json: audit exception "${id}" needs the package's exact "version"`);
    }
    for (const field of ['justification', 'remove']) {
      if (typeof entry?.[field] !== 'string' || entry[field].trim().length < 10) {
        errors.push(`dependency-allowlist.json: audit exception "${id}" needs "${field}"`);
      }
    }
    checkReviewDate(`audit exception "${id}"`, 're-check the advisory', entry?.reviewBy, { now, reviewDates }, errors);
  }

  // A security fix younger than pnpm's 7-day rule is let in at one exact version, with the advisories it fixes and
  // its publish time; the check adds the 7 days and refuses the entry from then on (owner, 2026-12-04: "security fixes
  // are not to wait"). The matching minimumReleaseAgeExclude line is read below, the lockfile's version further down.
  const releaseAgeExceptions = allow.releaseAgeExceptions ?? {};
  for (const [key, entry] of Object.entries(releaseAgeExceptions)) {
    const exact = key.match(EXACT_PACKAGE_VERSION);
    if (!exact) {
      errors.push(
        `dependency-allowlist.json: release-age exception "${key}" must be one exact version, ${EXACT_PACKAGE_VERSION_TEXT}`,
      );
    } else {
      checkForbidden(exact[1], 'dependency-allowlist.json releaseAgeExceptions', errors);
    }
    const advisories = entry?.advisories;
    if (!Array.isArray(advisories) || advisories.length === 0 || !advisories.every((id) => GHSA_ID.test(id))) {
      errors.push(
        `dependency-allowlist.json: release-age exception "${key}" needs "advisories", the GitHub advisory IDs it fixes`,
      );
    }
    const released = entry?.released;
    if (typeof released !== 'string' || !RELEASE_TIME.test(released) || Number.isNaN(Date.parse(released))) {
      errors.push(`dependency-allowlist.json: release-age exception "${key}" needs "released", its publish time (UTC)`);
    } else if (Date.parse(released) > now.getTime()) {
      errors.push(`dependency-allowlist.json: release-age exception "${key}" has a publish time in the future`);
    }
    if (typeof entry?.justification !== 'string' || entry.justification.trim().length < 10) {
      errors.push(`dependency-allowlist.json: release-age exception "${key}" needs "justification"`);
    }
    if (typeof entry?.approvedBy !== 'string' || entry.approvedBy.trim() === '') {
      errors.push(
        `dependency-allowlist.json: release-age exception "${key}" needs "approvedBy", the owner's approval (who, when, the words)`,
      );
    }
  }

  // --- pnpm-workspace.yaml -------------------------------------------------
  const wsPath = join(webDir, 'pnpm-workspace.yaml');
  if (!existsSync(wsPath)) {
    errors.push('pnpm-workspace.yaml is missing (it carries the pnpm supply-chain settings)');
  } else {
    const { settings, errors: yamlErrors } = parseWorkspaceYaml(readFileSync(wsPath, 'utf8'));
    errors.push(...yamlErrors);
    for (const [key, rule] of Object.entries(REQUIRED_PNPM_SETTINGS)) {
      const value = settings[key];
      if (value === undefined || typeof value !== 'string' || !rule.ok(value)) {
        errors.push(`pnpm-workspace.yaml: "${key}" must be ${rule.expect} (found ${JSON.stringify(value)})`);
      }
    }
    for (const key of Object.keys(settings)) {
      if (!ALLOWED_PNPM_SETTINGS.has(key)) {
        errors.push(
          `pnpm-workspace.yaml: "${key}" is not on the reviewed settings list; settings such as registries, overrides or policy exclusions can redirect or weaken installs`,
        );
      }
    }
    const overrides = settings.overrides ?? {};
    if (typeof overrides !== 'object' || overrides === null) {
      errors.push('pnpm-workspace.yaml: "overrides" must be a map');
    } else {
      for (const [name, version] of Object.entries(overrides)) {
        const entry = allowedOverrides[name];
        if (!entry) {
          errors.push(
            `pnpm-workspace.yaml: override "${name}" is not in dependency-allowlist.json "overrides"; forcing a version requires a reviewed entry with a reason and when to remove it`,
          );
        } else if (version !== entry.version || !EXACT_VERSION.test(version)) {
          errors.push(
            `pnpm-workspace.yaml: override "${name}" must be the exact version dependency-allowlist.json lists (${entry.version}), found "${version}"`,
          );
        }
      }
      for (const name of Object.keys(allowedOverrides)) {
        if (!(name in overrides)) {
          errors.push(
            `dependency-allowlist.json: override "${name}" isn't in pnpm-workspace.yaml; remove the entry with the override`,
          );
        }
      }
    }
    const auditConfig = settings.auditConfig ?? {};
    const ignored = Array.isArray(auditConfig.ignoreGhsas) ? auditConfig.ignoreGhsas : [];
    if (typeof auditConfig !== 'object' || auditConfig === null || Array.isArray(auditConfig)) {
      errors.push('pnpm-workspace.yaml: "auditConfig" must be a map');
    } else {
      for (const key of Object.keys(auditConfig)) {
        if (key !== 'ignoreGhsas' || !Array.isArray(auditConfig[key])) {
          errors.push(
            `pnpm-workspace.yaml: auditConfig may hold only "ignoreGhsas", a list of advisories listed in dependency-allowlist.json "auditIgnores" (found "${key}")`,
          );
        }
      }
      for (const id of ignored) {
        if (!auditIgnores[id]) {
          errors.push(
            `pnpm-workspace.yaml: audit exception "${id}" is not in dependency-allowlist.json "auditIgnores"; ignoring an advisory requires a reviewed entry with the package, its version, why and when to remove it`,
          );
        }
      }
      for (const id of Object.keys(auditIgnores)) {
        if (!ignored.includes(id)) {
          errors.push(
            `dependency-allowlist.json: audit exception "${id}" isn't in pnpm-workspace.yaml auditConfig.ignoreGhsas; remove the entry with it`,
          );
        }
      }
    }
    const excludeSetting = settings.minimumReleaseAgeExclude ?? [];
    const excluded = Array.isArray(excludeSetting) ? excludeSetting : [];
    if (!Array.isArray(excludeSetting) && Object.keys(excludeSetting).length > 0) {
      errors.push('pnpm-workspace.yaml: "minimumReleaseAgeExclude" must be a list of name@x.y.z');
    }
    const seenExcluded = new Set();
    for (const item of excluded) {
      // One line per exception: a second copy would outlive a cleanup that removes one line and the entry.
      if (seenExcluded.has(item)) {
        errors.push(`pnpm-workspace.yaml: minimumReleaseAgeExclude "${item}" is listed more than once; keep one line`);
        continue;
      }
      seenExcluded.add(item);
      if (!EXACT_PACKAGE_VERSION.test(item)) {
        errors.push(
          `pnpm-workspace.yaml: minimumReleaseAgeExclude "${item}" must be one exact version, ${EXACT_PACKAGE_VERSION_TEXT}`,
        );
      } else if (!Object.hasOwn(releaseAgeExceptions, item)) {
        errors.push(
          `pnpm-workspace.yaml: minimumReleaseAgeExclude "${item}" is not in dependency-allowlist.json "releaseAgeExceptions"; skipping the 7-day rule requires a reviewed entry with its advisories, its publish time, why and the owner's approval`,
        );
      }
    }
    const ageMinutes = Number(settings.minimumReleaseAge);
    for (const [key, entry] of Object.entries(releaseAgeExceptions)) {
      if (!excluded.includes(key)) {
        errors.push(
          `dependency-allowlist.json: release-age exception "${key}" isn't in pnpm-workspace.yaml minimumReleaseAgeExclude; remove the entry with it`,
        );
      }
      // The exception ends when its version passes the 7-day rule; the image build alone skips that, like a review date.
      const released = Date.parse(entry?.released ?? '');
      if (reviewDates && Number.isFinite(released) && Number.isFinite(ageMinutes)) {
        const ends = new Date(released + ageMinutes * 60_000);
        if (now >= ends) {
          errors.push(
            `dependency-allowlist.json: release-age exception "${key}" ended at ${ends.toISOString()}, when the version passed the 7-day rule; remove it and its minimumReleaseAgeExclude line`,
          );
        }
      }
    }
    const builds = settings.allowBuilds;
    if (typeof builds !== 'object' || builds === null) {
      errors.push('pnpm-workspace.yaml: "allowBuilds" must be present as a map (use {} when empty)');
    } else {
      for (const [name, value] of Object.entries(builds)) {
        if (value === 'true' && !allow.allowBuilds?.[name]) {
          errors.push(
            `pnpm-workspace.yaml: build scripts for "${name}" are allowed but not approved in dependency-allowlist.json "allowBuilds"`,
          );
        } else if (value !== 'true' && value !== 'false') {
          errors.push(`pnpm-workspace.yaml: allowBuilds "${name}" must be true or false (found "${value}")`);
        }
      }
    }
  }

  // --- .npmrc -------------------------------------------------------------
  const npmrcPath = join(webDir, '.npmrc');
  const npmrc = existsSync(npmrcPath) ? parseNpmrc(readFileSync(npmrcPath, 'utf8')) : {};
  for (const [key, expected] of Object.entries(REQUIRED_NPMRC)) {
    if (npmrc[key] !== expected) errors.push(`.npmrc: "${key}" must be "${expected}"`);
  }
  for (const [key, value] of Object.entries(npmrc)) {
    if (!ALLOWED_NPMRC.has(key)) {
      errors.push(`.npmrc: "${key}" is not allowed; only ${[...ALLOWED_NPMRC.keys()].join(', ')} may be set`);
    } else if (!(key in REQUIRED_NPMRC) && ALLOWED_NPMRC.get(key) !== value) {
      errors.push(`.npmrc: "${key}" must be "${ALLOWED_NPMRC.get(key)}"`);
    }
  }

  // --- pnpm-lock.yaml ------------------------------------------------------
  const lockPath = join(webDir, 'pnpm-lock.yaml');
  const hasDeps = Object.keys(pkg.dependencies ?? {}).length + Object.keys(pkg.devDependencies ?? {}).length > 0;
  if (!existsSync(lockPath)) {
    if (hasDeps) errors.push('pnpm-lock.yaml is missing; installs must use a committed lockfile');
  } else {
    const {
      errors: lockErrors,
      names,
      overrides: lockOverrides,
      versions,
    } = parseLockfile(readFileSync(lockPath, 'utf8'));
    // An audit exception holds only while the lockfile has its package at exactly the version it was granted for.
    for (const [id, entry] of Object.entries(auditIgnores)) {
      const held = [...(versions.get(entry?.package) ?? [])].sort();
      if (held.length !== 1 || held[0] !== entry?.version) {
        errors.push(
          `dependency-allowlist.json: audit exception "${id}" is for ${entry?.package} ${entry?.version}, but the lockfile has ${held.length > 0 ? held.join(', ') : 'none'}; re-check the advisory, then remove or update the entry`,
        );
      }
    }
    // A release-age exception holds only while the lockfile has that package at that version.
    for (const key of Object.keys(releaseAgeExceptions)) {
      const exact = key.match(EXACT_PACKAGE_VERSION);
      if (exact && !versions.get(exact[1])?.has(exact[2])) {
        errors.push(
          `dependency-allowlist.json: release-age exception "${key}" is not in pnpm-lock.yaml; remove the entry`,
        );
      }
    }
    errors.push(...lockErrors);
    for (const name of names) checkForbidden(name, 'pnpm-lock.yaml', errors);
    const wanted = existsSync(wsPath)
      ? (parseWorkspaceYaml(readFileSync(wsPath, 'utf8')).settings.overrides ?? {})
      : {};
    const same = (a, b) =>
      Object.keys(a).length === Object.keys(b).length && Object.entries(a).every(([k, v]) => b[k] === v);
    if (typeof wanted === 'object' && wanted !== null && !same(wanted, lockOverrides)) {
      errors.push(
        'pnpm-lock.yaml: its "overrides" differ from pnpm-workspace.yaml\'s; run pnpm install and commit the lockfile',
      );
    }
  }

  return errors;
}

const isMain = process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (isMain) {
  const args = process.argv.slice(2);
  const dir = args.find((a) => !a.startsWith('--'));
  const webDir = resolve(dir ?? join(dirname(fileURLToPath(import.meta.url)), '..'));
  const errors = checkPolicy(webDir, { reviewDates: !args.includes('--skip-review-dates') });
  if (errors.length > 0) {
    console.error(`Dependency policy check FAILED (${errors.length} problem(s)):`);
    for (const e of errors) console.error(`  - ${e}`);
    process.exit(1);
  }
  console.log('Dependency policy check passed.');
}
