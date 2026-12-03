import { useSyncExternalStore, type AnchorHTMLAttributes, type MouseEvent, type ReactNode } from 'react';

/**
 * A small client-side router on the browser's history API (owner, DEC-040: no routing package in
 * slice 3). The server answers every path without a file extension with the SPA shell, so a route
 * must never end in a segment with a dot. `/api` and `/health` belong to the server.
 */

const listeners = new Set<() => void>();
let moves = 0;

function notify() {
  moves += 1;
  listeners.forEach((listener) => listener());
}

/**
 * A page that mustn't be left without asking (the shown-once API token, slice 8): it sees every move inside the app
 * first and returns true to hold it, then calls `leave` if the person leaves all the same. A full page load or a
 * closed tab is the browser's to ask about (`beforeunload`).
 */
export type LeaveGuard = (to: string, leave: () => void) => boolean;

let leaveGuard: LeaveGuard | null = null;

/** Sets the page's guard; the function it returns removes it (and no guard set since). */
export function setLeaveGuard(guard: LeaveGuard): () => void {
  leaveGuard = guard;
  return () => {
    if (leaveGuard === guard) leaveGuard = null;
  };
}

/** The address the app shows, which the browser's Back and Forward have already left when a guard holds them. */
let shown = browserAddress();

/**
 * Where an entry is in the browser's history (#94). The entries of one series are numbered one after the other, so a
 * move between two of them is a known number of steps. A new entry takes the next number from the entry it is written
 * from, as `history.state` holds it then; an entry without a place (the first the app sees, or a `#fragment` entry the
 * browser made) starts a new series. Places in two series don't compare.
 */
interface Place {
  series: string;
  at: number;
}

function placeOf(state: unknown): Place | null {
  const place: unknown =
    typeof state === 'object' && state !== null ? (state as { goldmark?: unknown }).goldmark : null;
  return typeof place === 'object' &&
    place !== null &&
    typeof (place as Place).series === 'string' &&
    Number.isInteger((place as Place).at)
    ? (place as Place)
    : null;
}

/** Starts a new series at the current entry and returns its place. */
function stamp(): Place {
  const place = { series: Math.random().toString(36).slice(2) + Date.now().toString(36), at: 0 };
  window.history.replaceState({ goldmark: place }, '');
  return place;
}

function same(a: Place, b: Place) {
  return a.series === b.series && a.at === b.at;
}

/** The place of the entry the app shows. */
let current = placeOf(window.history.state) ?? stamp();
/**
 * Where the router's own `history.go()` arrives: back on a held page, or on after Leave. For Leave, also the address
 * it chose: if the browser lands anywhere else, the router goes there as it did before #94, so Leave always leaves.
 */
let goingTo: { place: Place; leaveTo: string | null } | null = null;
/** Leave pressed before the return to the held page landed: it goes once the return lands, or to `to` if it doesn't. */
let leaveWhenBack: { to: string; go: () => void } | null = null;

/** Writes an entry for `to`, after the browser's current one or in its place, numbered from that one. */
function write(to: string, replace: boolean) {
  const here = placeOf(window.history.state) ?? stamp();
  const place = replace ? here : { series: here.series, at: here.at + 1 };
  if (replace) {
    window.history.replaceState({ goldmark: place }, '', to);
  } else {
    window.history.pushState({ goldmark: place }, '', to);
  }
  current = place;
}

function move(to: string, replace: boolean) {
  write(to, replace);
  shown = to;
  notify();
}

function settle(to: string, place: Place) {
  current = place;
  shown = to;
  notify();
}

/**
 * How many times the address has changed since the app loaded: every `navigate` and every move through the
 * browser's history. Something that waits for an answer compares it before and after, so the answer isn't applied
 * to an address the person has left, even when they came back to the same one (Back, then Forward).
 */
export function navigationCount(): number {
  return moves;
}

window.addEventListener('popstate', (event) => {
  const to = browserAddress();
  const arrived = placeOf(event.state) ?? stamp();
  if (goingTo) {
    const { place: expected, leaveTo } = goingTo;
    const waiting = leaveWhenBack;
    goingTo = null;
    leaveWhenBack = null;
    if (same(arrived, expected)) {
      // The router's own move: back on the held page, which shows already, or on after Leave.
      if (!same(arrived, current)) settle(to, arrived);
      waiting?.go();
      return;
    }
    // The browser landed elsewhere. A Leave on its way, or waiting for the return, goes to its address as a new entry.
    const left = leaveTo ?? waiting?.to;
    if (left !== undefined) {
      move(left, false);
      return;
    }
  }
  // The browser has moved already. A guard that holds the move gets the page's own entry back while it asks: the
  // router goes back the same number of steps, and Leave goes them again, so the history keeps every entry. When the
  // number isn't known (two series), it writes the page's address as a new entry instead, and never goes 0 steps,
  // which would reload the page.
  const steps = arrived.series === current.series ? arrived.at - current.at : 0;
  const held = current;
  // Leave goes the person's steps again only from the held page's own entry. If they moved on in the history since
  // (to an entry of the same page, which isn't held), the steps no longer lead there: it goes to `to` as a new entry.
  const go = () => {
    if (same(current, held)) {
      goingTo = { place: arrived, leaveTo: to };
      window.history.go(steps);
    } else {
      move(to, false);
    }
  };
  const leave = steps
    ? () => {
        if (goingTo) leaveWhenBack = { to, go };
        else go();
      }
    : () => move(to, false);
  if (leaveGuard?.(to, leave)) {
    if (steps) {
      goingTo = { place: current, leaveTo: null };
      window.history.go(-steps);
    } else {
      write(shown, false);
    }
    return;
  }
  settle(to, arrived);
});

function subscribe(listener: () => void) {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

function browserAddress() {
  return window.location.pathname + window.location.search + window.location.hash;
}

/** The address the app shows: during a held move the browser is elsewhere for a moment, and the page stays. */
function shownAddress() {
  return shown;
}

export interface Location {
  pathname: string;
  search: URLSearchParams;
  hash: string;
}

export function useLocation(): Location {
  const href = useSyncExternalStore(subscribe, shownAddress);
  const url = new URL(href, window.location.origin);
  return { pathname: url.pathname, search: url.searchParams, hash: url.hash };
}

export function navigate(to: string, options: { replace?: boolean } = {}): void {
  const replace = options.replace ?? false;
  if (leaveGuard?.(to, () => move(to, replace))) return;
  move(to, replace);
}

/** A same-origin path to return to after sign-in; anything else (another origin, `//host`) becomes `/`. */
export function safeReturnPath(value: string | null): string {
  if (!value || !value.startsWith('/') || value.startsWith('//') || value.startsWith('/\\')) {
    return '/';
  }
  return value;
}

/** Follows a link inside the app without reloading; modified clicks open as the browser would. */
export function followLink(event: MouseEvent<HTMLElement>, to: string): void {
  if (
    event.defaultPrevented ||
    event.button !== 0 ||
    event.metaKey ||
    event.ctrlKey ||
    event.shiftKey ||
    event.altKey
  ) {
    return;
  }
  event.preventDefault();
  navigate(to);
}

export function RouterLink({
  to,
  children,
  ...rest
}: { to: string; children: ReactNode } & AnchorHTMLAttributes<HTMLAnchorElement>) {
  return (
    <a href={to} onClick={(event) => followLink(event, to)} {...rest}>
      {children}
    </a>
  );
}
