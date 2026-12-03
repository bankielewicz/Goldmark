import { Spinner, makeStyles, tokens } from '@fluentui/react-components';
import { useEffect } from 'react';

import { ApiTokensPage } from './pages/ApiTokensPage';
import { AuditPage } from './pages/AuditPage';
import { CiPage } from './pages/CiPage';
import { EnrolmentPage } from './pages/EnrolmentPage';
import { GraphPage } from './pages/GraphPage';
import { SearchPage } from './pages/SearchPage';
import { DashboardPage, ForbiddenPage, NotFoundPage } from './pages/SimplePages';
import { SignInPage } from './pages/SignInPage';
import { TwoFactorPage } from './pages/TwoFactorPage';
import { TypesPage } from './pages/TypesPage';
import { UsersPage } from './pages/UsersPage';
import { useAsOf } from './asOf';
import { navigate, safeReturnPath, useLocation } from './router';
import { canReadAudit, isAdmin, useSession } from './session';
import { AppShell } from './shell/AppShell';
import { ErrorBar, UnauthenticatedLayout } from './ui/common';

const useStyles = makeStyles({
  loading: {
    minHeight: '100vh',
    display: 'flex',
    alignItems: 'center',
    justifyContent: 'center',
    backgroundColor: tokens.colorNeutralBackground3,
  },
});

/** A path segment as typed; a malformed escape ("%E0%A4") stays as it is, and the CI page says it isn't a CI ID. */
function decodedSegment(segment: string): string {
  try {
    return decodeURIComponent(segment);
  } catch {
    return segment;
  }
}

function Redirect({ to }: { to: string }) {
  useEffect(() => navigate(to, { replace: true }), [to]);
  return null;
}

/**
 * The routes (DEC-040: an in-repo router). Unauthenticated: /sign-in, /setup, /invite, /reset and
 * /password-reset (their token in the URL fragment). Signed in, inside the app shell: /, /search and /ci/{id} (slice 5,
 * US-53's stable deep links: docs/integration/deep-links.md), /graph (slice 6), /types and /users (Admin only), /api-tokens (slice
 * 8, Admin only), /audit (Admin and Auditor) and /account/two-factor. Anything else signed in is "not found"; signed out, it leads
 * to sign-in and back afterwards.
 */
export function App() {
  const styles = useStyles();
  const session = useSession();
  const { pathname, search } = useLocation();
  // A CI's page is one page per moment (src/asOf.ts): the moment is part of its key.
  const moment = useAsOf() ?? 'now';

  if (pathname === '/setup') return <EnrolmentPage route="setup" />;
  if (pathname === '/invite' || pathname === '/reset' || pathname === '/password-reset') {
    return <EnrolmentPage route="link" />;
  }

  if (session.loading) {
    return (
      <div className={styles.loading}>
        <Spinner label="Loading Goldmark…" />
      </div>
    );
  }

  if (session.failure && !session.user) {
    return (
      <UnauthenticatedLayout>
        <ErrorBar error={session.failure} onRetry={() => void session.reload()} />
      </UnauthenticatedLayout>
    );
  }

  if (pathname === '/sign-in') {
    return session.user ? <Redirect to={safeReturnPath(search.get('next'))} /> : <SignInPage />;
  }

  if (!session.user) {
    const next =
      pathname === '/'
        ? ''
        : `?next=${encodeURIComponent(pathname + (search.size > 0 ? `?${search.toString()}` : ''))}`;
    return <Redirect to={`/sign-in${next}`} />;
  }

  let page;
  if (pathname === '/') {
    page = <DashboardPage />;
  } else if (pathname === '/types') {
    page = isAdmin(session.user) ? (
      <TypesPage />
    ) : (
      <ForbiddenPage
        title="Types & attributes"
        crumbs={[{ label: 'Administration' }, { label: 'Types & attributes' }]}
      />
    );
  } else if (pathname === '/users') {
    page = isAdmin(session.user) ? (
      <UsersPage />
    ) : (
      <ForbiddenPage title="Users & roles" crumbs={[{ label: 'Administration' }, { label: 'Users & roles' }]} />
    );
  } else if (pathname === '/api-tokens') {
    page = isAdmin(session.user) ? (
      <ApiTokensPage />
    ) : (
      <ForbiddenPage title="API tokens" crumbs={[{ label: 'Integration' }, { label: 'API tokens' }]} />
    );
  } else if (pathname === '/audit') {
    page = canReadAudit(session.user) ? (
      <AuditPage />
    ) : (
      <ForbiddenPage title="the audit log" crumbs={[{ label: 'Administration' }, { label: 'Audit log' }]} />
    );
  } else if (pathname === '/search') {
    page = <SearchPage />;
  } else if (pathname === '/graph') {
    page = <GraphPage />;
  } else if (pathname.startsWith('/ci/') && pathname.split('/').length === 3) {
    page = <CiPage key={`${pathname} ${moment}`} id={decodedSegment(pathname.slice('/ci/'.length))} />;
  } else if (pathname === '/account/two-factor') {
    page = <TwoFactorPage />;
  } else {
    page = <NotFoundPage />;
  }
  return <AppShell>{page}</AppShell>;
}
