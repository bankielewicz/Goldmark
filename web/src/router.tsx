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
let shown = window.location.pathname + window.location.search + window.location.hash;

function move(to: string, replace: boolean) {
  if (replace) {
    window.history.replaceState(null, '', to);
  } else {
    window.history.pushState(null, '', to);
  }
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

window.addEventListener('popstate', () => {
  const to = snapshot();
  // The browser has moved already: a guard that holds the move gets the page's own address back while it asks.
  if (leaveGuard?.(to, () => move(to, false))) {
    window.history.pushState(null, '', shown);
    return;
  }
  shown = to;
  notify();
});

function subscribe(listener: () => void) {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

function snapshot() {
  return window.location.pathname + window.location.search + window.location.hash;
}

export interface Location {
  pathname: string;
  search: URLSearchParams;
  hash: string;
}

export function useLocation(): Location {
  const href = useSyncExternalStore(subscribe, snapshot);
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
