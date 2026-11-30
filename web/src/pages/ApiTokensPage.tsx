import {
  Badge,
  Button,
  Checkbox,
  Dialog,
  DialogActions,
  DialogBody,
  DialogContent,
  DialogSurface,
  DialogTitle,
  DrawerBody,
  DrawerHeader,
  DrawerHeaderTitle,
  Field,
  InlineDrawer,
  Input,
  Link,
  Menu,
  MenuItem,
  MenuList,
  MenuPopover,
  MenuTrigger,
  MessageBar,
  MessageBarBody,
  OverlayDrawer,
  Radio,
  RadioGroup,
  Skeleton,
  SkeletonItem,
  Spinner,
  Table,
  TableBody,
  TableCell,
  TableHeader,
  TableHeaderCell,
  TableRow,
  Text,
  Textarea,
  Toast,
  ToastTitle,
  Toaster,
  Tooltip,
  makeStyles,
  mergeClasses,
  tokens,
  useId,
  useToastController,
} from '@fluentui/react-components';
import {
  AddRegular,
  CheckmarkCircleRegular,
  ClockRegular,
  CopyRegular,
  DiamondDismiss12Filled,
  DismissRegular,
  DocumentBulletListClockRegular,
  MoreHorizontalRegular,
  ProhibitedRegular,
  WarningRegular,
} from '@fluentui/react-icons';
import { useCallback, useEffect, useRef, useState, type FormEvent, type ReactNode } from 'react';

import { api, ApiError } from '../api';
import { usePreferences } from '../preferences';
import { followLink, navigate, setLeaveGuard, useLocation } from '../router';
import { useWide } from '../shell/AppShell';
import { PageHeader } from '../shell/PageHeader';
import {
  createErrors,
  createFields,
  createRequest,
  customDateRange,
  expiresSoon,
  expiryDate,
  expiryLine,
  expiryPresets,
  lastUsedText,
  maskedToken,
  statusLabels,
  tokenActor,
  tokenCount,
  tokenScopes,
  utcDate,
  utcMinute,
  type ApiToken,
  type CreatedToken,
  type CreateField,
  type Expiry,
  type ExpiryPreset,
  type TokenStatus,
  type TokenUsage,
  type TokenUse,
} from '../tokens';
import { ErrorBar, Notice, ScrollBox } from '../ui/common';
import { asApiError, TypeIcon } from '../ui/inventory';
import { OutcomeBadge } from './AuditPage';

const phoneQuery = '(max-width: 599px)';

const srOnly = {
  position: 'absolute',
  width: '1px',
  height: '1px',
  margin: '-1px',
  overflow: 'hidden',
  clipPath: 'inset(50%)',
  whiteSpace: 'nowrap',
} as const;

const useStyles = makeStyles({
  // The shown-once panel above the table (the Notes board, item 11; the Secrets board's single value).
  once: {
    flexShrink: 0,
    backgroundColor: tokens.colorNeutralBackground1,
    border: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
    borderRadius: tokens.borderRadiusLarge,
    padding: `${tokens.spacingVerticalL} ${tokens.spacingHorizontalXL}`,
    display: 'flex',
    flexDirection: 'column',
    gap: tokens.spacingVerticalM,
  },
  onceHeading: {
    margin: 0,
    alignSelf: 'flex-start',
    fontSize: tokens.fontSizeBase400,
    lineHeight: tokens.lineHeightBase400,
    fontWeight: tokens.fontWeightSemibold,
    borderRadius: tokens.borderRadiusSmall,
    ':focus-visible': { outlineOffset: '2px' },
  },
  secretField: { maxWidth: '680px' },
  secretBox: {
    display: 'flex',
    alignItems: 'center',
    flexWrap: 'wrap',
    gap: tokens.spacingHorizontalS,
    padding: `${tokens.spacingVerticalS} ${tokens.spacingHorizontalS} ${tokens.spacingVerticalS} ${tokens.spacingHorizontalM}`,
    backgroundColor: tokens.colorNeutralBackground2,
    border: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
    borderRadius: tokens.borderRadiusMedium,
  },
  // The read-only Textarea wraps the secret on a phone instead of scrolling it out of view (Notes item 11).
  secret: {
    flexGrow: 1,
    flexShrink: 1,
    flexBasis: '280px',
    minWidth: 0,
    padding: 0,
    backgroundColor: 'transparent',
    '::after': { display: 'none' },
  },
  secretText: {
    minHeight: 0,
    padding: 0,
    fontFamily: tokens.fontFamilyMonospace,
    fontSize: tokens.fontSizeBase400,
    lineHeight: '22px',
    fontWeight: tokens.fontWeightSemibold,
    color: tokens.colorNeutralForeground1,
    wordBreak: 'break-all',
    overflow: 'hidden',
  },
  copy: { flexShrink: 0 },
  layout: { display: 'flex', gap: tokens.spacingHorizontalL, alignItems: 'flex-start', minHeight: 0 },
  // `position`: the table's visually hidden caption has the box as its container, so it can't widen the page.
  region: {
    position: 'relative',
    flexGrow: 1,
    minWidth: 0,
    overflowX: 'auto',
    backgroundColor: tokens.colorNeutralBackground1,
    border: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
    borderRadius: tokens.borderRadiusLarge,
  },
  table: { minWidth: '760px' },
  wideTable: { minWidth: '1060px' },
  caption: srOnly,
  srOnly,
  name: { fontWeight: tokens.fontWeightSemibold, whiteSpace: 'nowrap' },
  mono: { fontFamily: tokens.fontFamilyMonospace, color: tokens.colorNeutralForeground2, whiteSpace: 'nowrap' },
  muted: { color: tokens.colorNeutralForeground2, whiteSpace: 'nowrap', fontVariantNumeric: 'tabular-nums' },
  secondary: { color: tokens.colorNeutralForeground2 },
  badges: { display: 'flex', flexWrap: 'wrap', gap: tokens.spacingHorizontalXS },
  // A badge is one line, as the Badges board draws them; badges wrap as a whole, beside or under each other.
  badge: { whiteSpace: 'nowrap', flexShrink: 0 },
  scope: { fontFamily: tokens.fontFamilyMonospace, whiteSpace: 'nowrap' },
  expires: {
    display: 'flex',
    alignItems: 'center',
    flexWrap: 'wrap',
    gap: `${tokens.spacingVerticalXS} ${tokens.spacingHorizontalS}`,
  },
  date: { whiteSpace: 'nowrap', fontVariantNumeric: 'tabular-nums' },
  time: {
    whiteSpace: 'nowrap',
    borderRadius: tokens.borderRadiusSmall,
    ':focus-visible': {
      outline: `${tokens.strokeWidthThick} solid ${tokens.colorStrokeFocus2}`,
      outlineOffset: '2px',
    },
  },
  never: { color: tokens.colorNeutralForeground3 },
  highlight: {
    backgroundColor: tokens.colorBrandBackground2,
    ':hover': { backgroundColor: tokens.colorBrandBackground2Hover },
  },
  actionsColumn: { width: '44px' },
  // The row menu is 180 px wide (the boards).
  rowMenu: { width: '180px' },
  empty: {
    flexShrink: 0,
    backgroundColor: tokens.colorNeutralBackground1,
    border: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
    borderRadius: tokens.borderRadiusLarge,
    padding: tokens.spacingHorizontalXXL,
    display: 'flex',
    flexDirection: 'column',
    gap: tokens.spacingVerticalS,
    alignItems: 'flex-start',
  },
  emptyTitle: {
    margin: 0,
    fontSize: tokens.fontSizeBase400,
    lineHeight: tokens.lineHeightBase400,
    fontWeight: tokens.fontWeightSemibold,
  },
  emptyText: { margin: 0, maxWidth: '640px', color: tokens.colorNeutralForeground2 },
  emptyAction: { marginTop: tokens.spacingVerticalXS },
  footer: {
    display: 'flex',
    justifyContent: 'space-between',
    gap: tokens.spacingHorizontalM,
    flexWrap: 'wrap',
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
    color: tokens.colorNeutralForeground3,
  },
  // View usage: an InlineDrawer of 400 px from 1100 px, an OverlayDrawer below, the full width on a phone (item 7).
  // It never shrinks: as a flex item that hides its overflow it would give its width to the table beside it, whose
  // one-line width is far larger, and shrink to nothing (as the navigation once did, DEC-047 item 11).
  panel: { width: '400px', flexShrink: 0 },
  overlayPanel: { width: '400px', maxWidth: '100vw', '@media (max-width: 599px)': { width: '100vw' } },
  panelTitle: { overflowWrap: 'anywhere' },
  panelBody: { display: 'flex', flexDirection: 'column', gap: tokens.spacingVerticalXL },
  facts: {
    margin: 0,
    display: 'grid',
    gridTemplateColumns: '96px minmax(0, 1fr)',
    gap: `10px ${tokens.spacingHorizontalM}`,
    alignItems: 'start',
  },
  term: { color: tokens.colorNeutralForeground3 },
  fact: {
    margin: 0,
    display: 'flex',
    flexWrap: 'wrap',
    alignItems: 'center',
    gap: `${tokens.spacingVerticalXS} ${tokens.spacingHorizontalS}`,
  },
  factMono: { margin: 0, fontFamily: tokens.fontFamilyMonospace },
  usage: { display: 'flex', flexDirection: 'column', gap: '10px' },
  usageHeading: {
    margin: 0,
    fontSize: tokens.fontSizeBase400,
    lineHeight: tokens.lineHeightBase400,
    fontWeight: tokens.fontWeightSemibold,
  },
  usageBox: { position: 'relative' },
  usageCell: { verticalAlign: 'top', paddingTop: tokens.spacingVerticalS, paddingBottom: tokens.spacingVerticalS },
  usageTime: { width: '96px' },
  usageOutcome: { width: '112px' },
  stack: { display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: '2px' },
  ciLink: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: tokens.spacingHorizontalXS,
    fontWeight: tokens.fontWeightSemibold,
    overflowWrap: 'anywhere',
  },
  ciIcon: { color: tokens.colorNeutralForeground2 },
  auditLink: {
    alignSelf: 'flex-start',
    display: 'inline-flex',
    alignItems: 'center',
    gap: tokens.spacingHorizontalSNudge,
    fontWeight: tokens.fontWeightSemibold,
  },
  usageLoading: { display: 'flex', flexDirection: 'column' },
  usageLoadingRow: {
    display: 'grid',
    gridTemplateColumns: '84px minmax(0, 1fr) 76px',
    gap: tokens.spacingHorizontalM,
    alignItems: 'start',
    padding: '10px 0',
    borderBottom: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
  },
  loadingStack: { display: 'flex', flexDirection: 'column', gap: '6px' },
  loadingShort: { width: '40px' },
  loadingHalf: { width: '45%' },
  // Create token: 520 px wide; on a phone the full width at the top (the boards).
  createSurface: {
    maxWidth: '520px',
    '@media (max-width: 599px)': { marginTop: 0 },
    '@media (max-width: 479px)': { borderRadius: 0, padding: tokens.spacingHorizontalL },
  },
  createContent: { display: 'flex', flexDirection: 'column', gap: tokens.spacingVerticalL },
  fieldset: {
    margin: 0,
    padding: 0,
    border: 'none',
    minWidth: 0,
    display: 'flex',
    flexDirection: 'column',
    gap: '6px',
  },
  legend: { padding: 0, marginBottom: '2px', fontWeight: tokens.fontWeightSemibold },
  // 4 px before the asterisk, as a Field's label has it.
  required: { paddingLeft: tokens.spacingHorizontalXS, color: tokens.colorPaletteRedForeground3 },
  hint: {
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
    color: tokens.colorNeutralForeground3,
  },
  error: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: tokens.spacingHorizontalXS,
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
    color: tokens.colorPaletteRedForeground1,
  },
  // Scopes: a 2 × 2 grid, read and write side by side; one column on a phone (Notes item 15).
  scopeGrid: {
    display: 'grid',
    gridTemplateColumns: 'repeat(2, minmax(0, 1fr))',
    gap: tokens.spacingHorizontalS,
    '@media (max-width: 479px)': { gridTemplateColumns: 'minmax(0, 1fr)' },
  },
  scopeCard: {
    border: `${tokens.strokeWidthThin} solid ${tokens.colorNeutralStroke2}`,
    borderRadius: tokens.borderRadiusMedium,
    display: 'flex',
  },
  scopeCheckbox: { alignItems: 'flex-start', flexGrow: 1 },
  scopeLabel: { display: 'flex', flexDirection: 'column', gap: '2px', minWidth: 0 },
  scopeName: { fontFamily: tokens.fontFamilyMonospace, fontWeight: tokens.fontWeightSemibold },
  scopeDescription: {
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
    color: tokens.colorNeutralForeground2,
  },
  // The presets wrap as whole options on a phone, never inside a label, 4 px between rows and 16 px between options (the
  // boards). The 16 px are each Radio's own 8 px on either side, so no column gap.
  presets: { flexWrap: 'wrap', rowGap: tokens.spacingVerticalXS },
  customDate: { paddingLeft: '22px' },
  dateInput: { width: '180px' },
  result: { color: tokens.colorNeutralForeground2, fontVariantNumeric: 'tabular-nums' },
  resultEmpty: { display: 'none' },
  // Revoke and leaving the page: the Overlays board's alert dialog, 480 px; on a phone the full width at the top.
  alertSurface: {
    maxWidth: '480px',
    '@media (max-width: 599px)': { marginTop: 0 },
    '@media (max-width: 479px)': { borderRadius: 0, padding: tokens.spacingHorizontalL },
  },
  dialogContent: { display: 'flex', flexDirection: 'column', gap: tokens.spacingVerticalM },
});

/** True below 600 px: a phone (the boards' phone layout). */
function usePhone(): boolean {
  const [phone, setPhone] = useState(() => window.matchMedia(phoneQuery).matches);
  useEffect(() => {
    const query = window.matchMedia(phoneQuery);
    const listener = () => setPhone(query.matches);
    query.addEventListener('change', listener);
    return () => query.removeEventListener('change', listener);
  }, []);
  return phone;
}

const description =
  'Tokens let scripts read and change the inventory through the API. Each token can do only what its scopes allow.';

/** A token without its secret, as the list holds it. */
function summaryOf(created: CreatedToken): ApiToken {
  return {
    id: created.id,
    name: created.name,
    lastFour: created.lastFour,
    scopes: created.scopes,
    createdAt: created.createdAt,
    createdBy: created.createdBy,
    expiresAt: created.expiresAt,
    lastUsedAt: created.lastUsedAt,
    revokedAt: created.revokedAt,
    revokedBy: created.revokedBy,
    status: created.status,
  };
}

/**
 * Screen 18, API tokens (US-06, DEC-048; the slice 8 boards `docs/design/screens/slice-8/`), for Admins: the tokens,
 * newest first, with their scopes, expiry, last use and status; Create token, whose secret is shown once above the
 * table; Revoke…; and View usage, a side panel with the token's last 20 actions and the way to the rest in the audit
 * log. A token acts as itself: the audit log, a CI's header and its History tab name it as who made a change.
 */
export function ApiTokensPage() {
  const styles = useStyles();
  const toasterId = useId('tokens-toaster');
  const { dispatchToast } = useToastController(toasterId);
  const wide = useWide();
  const phone = usePhone();
  const { compact } = usePreferences();
  const { search } = useLocation();
  const [list, setList] = useState<ApiToken[] | null>(null);
  const [failure, setFailure] = useState<ApiError | null>(null);
  const [creating, setCreating] = useState(false);
  // The new token and its secret, shown once; Done, or leaving the page, forgets it.
  const [created, setCreated] = useState<CreatedToken | null>(null);
  const [stored, setStored] = useState(false);
  const [revoking, setRevoking] = useState<ApiToken | null>(null);
  const [usage, setUsage] = useState<ApiToken | null>(null);
  // The move the leave guard holds while the person decides.
  const [leaving, setLeaving] = useState<{ leave: () => void } | null>(null);
  const onceHeading = useRef<HTMLHeadingElement>(null);
  const secretBox = useRef<HTMLTextAreaElement>(null);
  const opener = useRef<HTMLElement | null>(null);
  // Each row's "Actions for …" button by token, to take the focus back after Done and the usage panel. Not by an id: the
  // Menu gives the button its own, which names the menu.
  const actionButtons = useRef(new Map<string, HTMLButtonElement>());
  const request = useRef(0);
  const now = new Date();

  const load = useCallback(async () => {
    const mine = ++request.current;
    setFailure(null);
    try {
      const { data } = await api<{ tokens: ApiToken[] }>('GET', '/api/v1/tokens');
      if (request.current === mine) setList(data.tokens);
    } catch (error) {
      if (request.current === mine) setFailure(asApiError(error));
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load]);

  const toast = useCallback(
    (text: string) =>
      dispatchToast(
        <Toast>
          <ToastTitle media={<CheckmarkCircleRegular />}>{text}</ToastTitle>
        </Toast>,
        { intent: 'success', politeness: 'polite' },
      ),
    [dispatchToast],
  );

  // "Show … in API tokens" on the audit log opens that token's usage (`?token={id}`); the address goes back to the page's.
  const shownToken = search.get('token');
  useEffect(() => {
    if (!shownToken || !list) return;
    const token = list.find((t) => t.id === shownToken);
    if (token) setUsage(token);
    navigate('/api-tokens', { replace: true });
  }, [shownToken, list]);

  // While the secret shows, leaving the page asks first (the Secrets board): the browser asks before a page load or a
  // closed tab, the page before a move inside the app.
  useEffect(() => {
    if (!created) return undefined;
    const beforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault();
      event.returnValue = '';
    };
    window.addEventListener('beforeunload', beforeUnload);
    const removeGuard = setLeaveGuard((to, leave) => {
      if (new URL(to, window.location.origin).pathname === '/api-tokens') return false;
      setLeaving({ leave });
      return true;
    });
    return () => {
      window.removeEventListener('beforeunload', beforeUnload);
      removeGuard();
    };
  }, [created]);

  // After Create the dialog closes and focus moves to the panel's heading, so the warning is read next (Notes).
  const createdId = created?.id;
  useEffect(() => {
    if (!createdId) return undefined;
    const timer = window.setTimeout(() => onceHeading.current?.focus(), 0);
    return () => window.clearTimeout(timer);
  }, [createdId]);

  const openCreate = () => {
    opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    setCreating(true);
  };

  const cancelCreate = () => {
    setCreating(false);
    window.setTimeout(() => opener.current?.focus(), 0);
  };

  const onCreated = (token: CreatedToken) => {
    setCreating(false);
    setStored(false);
    setCreated(token);
    setList((current) => [summaryOf(token), ...(current ?? []).filter((t) => t.id !== token.id)]);
    void load();
  };

  const copySecret = () => {
    if (!created) return;
    const clipboard = navigator.clipboard as Clipboard | undefined;
    (clipboard ? clipboard.writeText(created.secret) : Promise.reject(new Error('No clipboard'))).then(
      () => toast('Copied to clipboard'),
      () => {
        // The person copies it themselves: the token is selected for them.
        secretBox.current?.focus();
        secretBox.current?.select();
        dispatchToast(
          <Toast>
            <ToastTitle>Couldn’t copy to the clipboard. The token is selected, so you can copy it yourself.</ToastTitle>
          </Toast>,
          { intent: 'error', politeness: 'assertive' },
        );
      },
    );
  };

  const focusActions = (id: string) => window.setTimeout(() => actionButtons.current.get(id)?.focus(), 0);

  const done = () => {
    const id = created?.id;
    setCreated(null);
    setStored(false);
    if (id) focusActions(id);
  };

  const closeUsage = () => {
    const id = usage?.id;
    setUsage(null);
    if (id) focusActions(id);
  };

  const highlighted = usage?.id ?? revoking?.id ?? created?.id ?? null;
  const empty = list !== null && list.length === 0;

  const statusBadge = (status: TokenStatus) => <StatusBadge status={status} />;

  const table = (
    <ScrollBox className={styles.region} label="API tokens, scrolls sideways">
      <Table
        size={compact ? 'small' : 'medium'}
        className={wide ? styles.wideTable : styles.table}
        aria-busy={list === null}
      >
        <caption className={styles.caption}>API tokens, newest first</caption>
        <TableHeader>
          <TableRow>
            <TableHeaderCell>Name</TableHeaderCell>
            <TableHeaderCell>Token</TableHeaderCell>
            <TableHeaderCell>Scopes</TableHeaderCell>
            {wide ? (
              <>
                <TableHeaderCell>Created by</TableHeaderCell>
                <TableHeaderCell>Created</TableHeaderCell>
              </>
            ) : null}
            <TableHeaderCell>Expires</TableHeaderCell>
            {wide ? <TableHeaderCell>Last used</TableHeaderCell> : null}
            <TableHeaderCell>Status</TableHeaderCell>
            <TableHeaderCell className={styles.actionsColumn}>
              <span className={styles.srOnly}>Actions</span>
            </TableHeaderCell>
          </TableRow>
        </TableHeader>
        <TableBody>
          {list === null
            ? [70, 85, 60, 78].map((width) => (
                <TableRow key={width} aria-hidden="true">
                  <TableCell>
                    <SkeletonItem size={12} style={{ width: `${width}%` }} />
                  </TableCell>
                  <TableCell>
                    <SkeletonItem size={12} style={{ width: '64px' }} />
                  </TableCell>
                  <TableCell>
                    <SkeletonItem size={20} style={{ width: '120px' }} />
                  </TableCell>
                  {wide ? (
                    <>
                      <TableCell>
                        <SkeletonItem size={12} style={{ width: '52px' }} />
                      </TableCell>
                      <TableCell>
                        <SkeletonItem size={12} style={{ width: '76px' }} />
                      </TableCell>
                    </>
                  ) : null}
                  <TableCell>
                    <SkeletonItem size={12} style={{ width: '76px' }} />
                  </TableCell>
                  {wide ? (
                    <TableCell>
                      <SkeletonItem size={12} style={{ width: '52px' }} />
                    </TableCell>
                  ) : null}
                  <TableCell>
                    <SkeletonItem size={20} style={{ width: '64px' }} />
                  </TableCell>
                  <TableCell />
                </TableRow>
              ))
            : list.map((token) => {
                const soon = expiresSoon(token, now);
                return (
                  <TableRow key={token.id} className={highlighted === token.id ? styles.highlight : undefined}>
                    <TableCell className={styles.name}>{token.name}</TableCell>
                    <TableCell className={styles.mono}>{maskedToken(token.lastFour)}</TableCell>
                    <TableCell>
                      <Scopes scopes={token.scopes} />
                    </TableCell>
                    {wide ? (
                      <>
                        <TableCell className={styles.mono}>{token.createdBy.userName}</TableCell>
                        <TableCell className={styles.muted}>{utcDate(token.createdAt)}</TableCell>
                      </>
                    ) : null}
                    <TableCell>
                      <span className={styles.expires}>
                        <span className={styles.date}>{expiryDate(token.expiresAt)}</span>
                        {soon ? <SoonBadge text={soon} /> : null}
                      </span>
                    </TableCell>
                    {wide ? (
                      <TableCell>
                        <LastUsed at={token.lastUsedAt} now={now} />
                      </TableCell>
                    ) : null}
                    <TableCell>{statusBadge(token.status)}</TableCell>
                    <TableCell>
                      <Menu positioning="below-end">
                        <MenuTrigger disableButtonEnhancement>
                          <Button
                            ref={(button) => {
                              if (button) actionButtons.current.set(token.id, button);
                              else actionButtons.current.delete(token.id);
                            }}
                            appearance="subtle"
                            icon={<MoreHorizontalRegular />}
                            aria-label={`Actions for ${token.name}`}
                          />
                        </MenuTrigger>
                        <MenuPopover className={styles.rowMenu}>
                          <MenuList>
                            <MenuItem onClick={() => setUsage(token)}>View usage</MenuItem>
                            {token.status === 'active' ? (
                              <MenuItem onClick={() => setRevoking(token)}>Revoke…</MenuItem>
                            ) : null}
                          </MenuList>
                        </MenuPopover>
                      </Menu>
                    </TableCell>
                  </TableRow>
                );
              })}
        </TableBody>
      </Table>
    </ScrollBox>
  );

  const createButton = (
    <Button appearance="primary" icon={<AddRegular />} aria-haspopup="dialog" onClick={openCreate}>
      Create token
    </Button>
  );

  const usageContent = usage ? <UsagePanel key={usage.id} token={usage} onClose={closeUsage} /> : null;

  return (
    <>
      <Toaster toasterId={toasterId} position="bottom-end" />
      <PageHeader
        crumbs={[{ label: 'Integration' }, { label: 'API tokens' }]}
        title="API tokens"
        {...(empty ? {} : { actions: createButton, description })}
      />
      {created ? (
        <section aria-labelledby="token-once-heading" className={styles.once}>
          <h2 id="token-once-heading" ref={onceHeading} tabIndex={-1} className={styles.onceHeading}>
            Token “{created.name}” created
          </h2>
          <MessageBar intent="warning" role="note">
            <MessageBarBody>
              <b>Copy this token now.</b> It cannot be shown again. If you lose it, revoke it and create a new one.
            </MessageBarBody>
          </MessageBar>
          <Field label="Token" className={styles.secretField}>
            <div className={styles.secretBox}>
              <Textarea
                appearance="filled-lighter"
                readOnly
                resize="none"
                rows={phone ? 2 : 1}
                spellCheck={false}
                tabIndex={-1}
                value={created.secret}
                className={styles.secret}
                textarea={{ ref: secretBox, className: styles.secretText }}
              />
              <Button className={styles.copy} icon={<CopyRegular />} onClick={copySecret}>
                Copy token
              </Button>
            </div>
          </Field>
          <Checkbox
            label="I have stored this token"
            checked={stored}
            onChange={(_, data) => setStored(data.checked === true)}
          />
          <div>
            <Button appearance="primary" disabled={!stored} onClick={done}>
              Done
            </Button>
          </div>
        </section>
      ) : null}
      {failure && !list ? (
        <ErrorBar error={failure} onRetry={() => void load()} message="Couldn’t load the tokens." />
      ) : null}
      {failure && list ? <ErrorBar error={failure} onRetry={() => void load()} /> : null}
      {empty ? (
        <section aria-label="No API tokens" className={styles.empty}>
          <p className={styles.emptyTitle}>No API tokens yet.</p>
          <p className={styles.emptyText}>{description}</p>
          <div className={styles.emptyAction}>{createButton}</div>
        </section>
      ) : null}
      {!empty && (list || !failure) ? (
        <div className={styles.layout}>
          {table}
          {wide && usage ? (
            <InlineDrawer
              as="aside"
              open
              position="end"
              separator
              className={styles.panel}
              aria-labelledby="usage-title"
            >
              {usageContent}
            </InlineDrawer>
          ) : null}
        </div>
      ) : null}
      <div className={styles.footer}>
        <span aria-live="polite">
          {list ? (empty ? '' : tokenCount(list.length)) : failure ? '' : 'Loading tokens…'}
        </span>
      </div>
      {!wide ? (
        <OverlayDrawer
          open={usage !== null}
          position="end"
          className={styles.overlayPanel}
          onOpenChange={(_, data) => (data.open ? undefined : closeUsage())}
          aria-labelledby="usage-title"
        >
          {usageContent}
        </OverlayDrawer>
      ) : null}
      {creating ? (
        <CreateTokenDialog onCancel={cancelCreate} onCreated={onCreated} onUnconfirmed={() => void load()} />
      ) : null}
      {revoking ? (
        <RevokeDialog
          token={revoking}
          onCancel={() => setRevoking(null)}
          onStale={() => void load()}
          onRevoked={() => {
            const name = revoking.name;
            setRevoking(null);
            toast(`Token “${name}” revoked`);
            setList(
              (current) =>
                current?.map((t) => (t.id === revoking.id ? { ...t, status: 'revoked' as const } : t)) ?? null,
            );
            void load();
          }}
        />
      ) : null}
      {leaving && created ? (
        <LeaveDialog
          name={created.name}
          onStay={() => setLeaving(null)}
          onLeave={() => {
            const { leave } = leaving;
            setLeaving(null);
            setCreated(null);
            leave();
          }}
        />
      ) : null}
    </>
  );
}

/** A token's status: icon and word (the Badges board's "API tokens" row; Notes item 16). */
function StatusBadge({ status }: { status: TokenStatus }) {
  const styles = useStyles();
  const icon =
    status === 'active' ? <CheckmarkCircleRegular /> : status === 'expired' ? <ClockRegular /> : <ProhibitedRegular />;
  return (
    <Badge
      appearance="tint"
      color={status === 'active' ? 'success' : 'informative'}
      icon={icon}
      className={styles.badge}
    >
      {statusLabels[status]}
    </Badge>
  );
}

/** "Expires in 9 days": severe, with the Warning icon (Notes item 4). */
function SoonBadge({ text }: { text: string }) {
  const styles = useStyles();
  return (
    <Badge appearance="tint" color="severe" icon={<WarningRegular />} className={styles.badge}>
      {text}
    </Badge>
  );
}

/** One subtle badge per scope, in monospace; they wrap in their cell. */
function Scopes({ scopes }: { scopes: string[] }) {
  const styles = useStyles();
  return (
    <span className={styles.badges}>
      {scopes.map((scope) => (
        <Badge key={scope} appearance="tint" color="subtle" className={styles.scope}>
          {scope}
        </Badge>
      ))}
    </span>
  );
}

/** "Last used": relative for a day, then a date; a focusable time whose Tooltip gives it in UTC (Notes item 12). */
function LastUsed({ at, now }: { at: string | null; now: Date }) {
  const styles = useStyles();
  if (!at) return <span className={styles.never}>Never</span>;
  return (
    <Tooltip content={utcMinute(at)} relationship="description">
      <time dateTime={at} tabIndex={0} className={styles.time}>
        {lastUsedText(at, now)}
      </time>
    </Tooltip>
  );
}

/**
 * Create token (the boards' "Create token" dialog): a name, the scopes as a 2 × 2 grid, and the expiry as a preset or a
 * date from tomorrow to 365 days ahead, with the line that says when the token ends. Errors appear on submit, under
 * their fields, with focus on the first (Notes item 14); the custom date is the browser's date field (DEC-047 item 10).
 */
function CreateTokenDialog({
  onCancel,
  onCreated,
  onUnconfirmed,
}: {
  onCancel: () => void;
  onCreated: (token: CreatedToken) => void;
  /** The request got no answer or a server error: the token may exist all the same, so the list reads again. */
  onUnconfirmed: () => void;
}) {
  const styles = useStyles();
  const [name, setName] = useState('');
  const [scopes, setScopes] = useState<string[]>([]);
  const [choice, setChoice] = useState<string>('90');
  const [date, setDate] = useState('');
  const [errors, setErrors] = useState<Partial<Record<CreateField, string>>>({});
  const [problem, setProblem] = useState<ApiError | null>(null);
  const [busy, setBusy] = useState(false);
  const nameRef = useRef<HTMLInputElement>(null);
  const scopeRef = useRef<HTMLInputElement>(null);
  const dateRef = useRef<HTMLInputElement>(null);
  const scopeHintId = useId('scope-hint');
  const scopeErrorId = useId('scope-error');
  const expiresId = useId('expires');
  const resultId = useId('expires-result');
  const descriptionId = useId('scope');
  const now = new Date();
  const range = customDateRange(now);
  const expiry: Expiry =
    choice === 'custom' ? { kind: 'date', date } : { kind: 'days', days: Number(choice) as ExpiryPreset };
  // No line under a date in error (the boards).
  const line = choice === 'custom' && errors.date ? null : expiryLine(expiry, now);
  // Errors appear on submit (Notes item 14); a field's own error goes once the person changes that field.
  const clearError = (field: CreateField) =>
    setErrors((current) =>
      current[field]
        ? (Object.fromEntries(Object.entries(current).filter(([key]) => key !== field)) as typeof current)
        : current,
    );

  const submit = async (event?: FormEvent) => {
    event?.preventDefault();
    if (busy) return;
    setBusy(true);
    setProblem(null);
    setErrors({});
    try {
      const { data } = await api<CreatedToken>('POST', '/api/v1/tokens', createRequest(name, scopes, expiry));
      onCreated(data);
    } catch (error) {
      const failure = asApiError(error);
      if (failure.code === 'validation') {
        const found = createErrors(failure.fieldErrors, name, new Date());
        setErrors(found);
        const first = createFields.find((field) => found[field]);
        const target = first === 'name' ? nameRef : first === 'scopes' ? scopeRef : first === 'date' ? dateRef : null;
        window.setTimeout(() => target?.current?.focus(), 0);
      } else {
        setProblem(failure);
        if (failure.isUnavailable) onUnconfirmed();
      }
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open modalType="modal" onOpenChange={(_, data) => (data.open ? undefined : onCancel())}>
      <DialogSurface className={styles.createSurface}>
        <form noValidate onSubmit={(event) => void submit(event)}>
          <DialogBody>
            <DialogTitle>Create token</DialogTitle>
            <DialogContent className={styles.createContent}>
              {problem ? (
                problem.isUnavailable ? (
                  <ErrorBar
                    error={problem}
                    onRetry={() => void submit()}
                    message="Couldn’t create the token. If the list shows it all the same, revoke it: its secret can’t be shown again."
                  />
                ) : (
                  <Notice intent="error">{problem.message}</Notice>
                )
              ) : null}
              <Field
                label="Name"
                required
                hint="What the token is for, like ‘cmdb-export nightly’"
                {...(errors.name ? { validationState: 'error' as const, validationMessage: errors.name } : {})}
              >
                <Input
                  input={{ ref: nameRef }}
                  maxLength={100}
                  autoComplete="off"
                  value={name}
                  onChange={(_, data) => {
                    setName(data.value);
                    clearError('name');
                  }}
                />
              </Field>
              <fieldset
                className={styles.fieldset}
                aria-describedby={errors.scopes ? `${scopeErrorId} ${scopeHintId}` : scopeHintId}
              >
                <legend className={styles.legend}>
                  Scopes
                  <span aria-hidden="true" className={styles.required}>
                    *
                  </span>
                </legend>
                <span id={scopeHintId} className={styles.hint}>
                  Choose at least one. No token can reach users, types and attributes, the audit log or other tokens.
                </span>
                <div className={styles.scopeGrid}>
                  {tokenScopes.map((scope, index) => {
                    const describedBy = `${descriptionId}-${index}`;
                    return (
                      <div key={scope.name} className={styles.scopeCard}>
                        <Checkbox
                          className={styles.scopeCheckbox}
                          input={{
                            'aria-describedby': describedBy,
                            ...(index === 0 ? { ref: scopeRef } : {}),
                          }}
                          checked={scopes.includes(scope.name)}
                          onChange={(_, data) => {
                            setScopes((current) =>
                              data.checked === true
                                ? [...current, scope.name]
                                : current.filter((s) => s !== scope.name),
                            );
                            clearError('scopes');
                          }}
                          label={
                            <span className={styles.scopeLabel}>
                              <span className={styles.scopeName}>{scope.name}</span>
                              <span id={describedBy} aria-hidden="true" className={styles.scopeDescription}>
                                {scope.description}
                              </span>
                            </span>
                          }
                        />
                      </div>
                    );
                  })}
                </div>
                {errors.scopes ? (
                  <span id={scopeErrorId} className={styles.error}>
                    <DiamondDismiss12Filled aria-hidden />
                    {errors.scopes}
                  </span>
                ) : null}
              </fieldset>
              <fieldset className={styles.fieldset} aria-describedby={resultId}>
                <legend id={expiresId} className={styles.legend}>
                  Expires
                </legend>
                <RadioGroup
                  layout="horizontal"
                  className={styles.presets}
                  aria-labelledby={expiresId}
                  value={choice}
                  onChange={(_, data) => {
                    setChoice(data.value);
                    clearError('date');
                  }}
                >
                  {expiryPresets.map((days) => (
                    <Radio key={days} value={String(days)} label={`${days} days`} />
                  ))}
                  <Radio value="custom" label="Custom date" />
                </RadioGroup>
                {choice === 'custom' ? (
                  <Field
                    className={styles.customDate}
                    label="Date (UTC)"
                    required
                    hint={`From ${range.min} to ${range.max}`}
                    {...(errors.date ? { validationState: 'error' as const, validationMessage: errors.date } : {})}
                  >
                    <Input
                      input={{ ref: dateRef }}
                      className={styles.dateInput}
                      type="date"
                      min={range.min}
                      max={range.max}
                      value={date}
                      onChange={(_, data) => {
                        setDate(data.value);
                        clearError('date');
                      }}
                    />
                  </Field>
                ) : null}
                <span id={resultId} aria-live="polite" className={line ? styles.result : styles.resultEmpty}>
                  {line ?? ''}
                </span>
              </fieldset>
            </DialogContent>
            <DialogActions>
              <Button onClick={onCancel}>Cancel</Button>
              <Button
                type="submit"
                appearance="primary"
                disabledFocusable={busy}
                {...(busy ? { icon: <Spinner size="tiny" /> } : {})}
              >
                Create token
              </Button>
            </DialogActions>
          </DialogBody>
        </form>
      </DialogSurface>
    </Dialog>
  );
}

/**
 * "Revoke token" (the Overlays board's dialog, Notes item 2): the consequence in a warning, focus starting on Cancel,
 * and a failure in the dialog with Retry; the token stops working at once.
 */
function RevokeDialog({
  token,
  onCancel,
  onRevoked,
  onStale,
}: {
  token: ApiToken;
  onCancel: () => void;
  onRevoked: () => void;
  /** It was revoked or expired meanwhile, or the request got no answer and may have revoked it: the list reads again. */
  onStale: () => void;
}) {
  const styles = useStyles();
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<ApiError | null>(null);
  const consequenceId = useId('revoke-consequence');

  const revoke = async () => {
    setBusy(true);
    setProblem(null);
    try {
      await api('POST', `/api/v1/tokens/${token.id}/revoke`, {});
      onRevoked();
    } catch (error) {
      const failure = asApiError(error);
      setProblem(failure);
      if (failure.status === 404 || failure.status === 409 || failure.isUnavailable) onStale();
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open modalType="alert" onOpenChange={(_, data) => (data.open ? undefined : onCancel())}>
      <DialogSurface className={styles.alertSurface} aria-describedby={consequenceId}>
        <DialogBody>
          <DialogTitle>Revoke token “{token.name}”?</DialogTitle>
          <DialogContent className={styles.dialogContent}>
            {problem ? (
              problem.isUnavailable ? (
                <ErrorBar
                  error={problem}
                  onRetry={() => void revoke()}
                  message="Couldn’t revoke the token. It may still work: check its status in the list."
                />
              ) : (
                <Notice intent="error">{problem.message}</Notice>
              )
            ) : null}
            <MessageBar intent="warning" id={consequenceId}>
              <MessageBarBody>
                Scripts using <span className={styles.factMono}>{maskedToken(token.lastFour)}</span> stop working at
                once. This cannot be undone.
              </MessageBarBody>
            </MessageBar>
          </DialogContent>
          <DialogActions>
            <Button onClick={onCancel}>Cancel</Button>
            <Button
              appearance="primary"
              disabledFocusable={busy}
              onClick={() => void revoke()}
              {...(busy ? { icon: <Spinner size="tiny" /> } : {})}
            >
              Revoke token
            </Button>
          </DialogActions>
        </DialogBody>
      </DialogSurface>
    </Dialog>
  );
}

/**
 * Leaving the page while the new token's secret shows (the Secrets board: "Leaving any other way asks for confirmation
 * first"), as the Forms board's "Leave without saving?" asks; Stay on this page has the focus.
 */
function LeaveDialog({ name, onStay, onLeave }: { name: string; onStay: () => void; onLeave: () => void }) {
  const styles = useStyles();
  const stayId = useId('stay');
  const bodyId = useId('leave-body');
  // After the dialog's own first focus (its first button), as an effect of this component's runs after its children's.
  useEffect(() => document.getElementById(stayId)?.focus(), [stayId]);
  return (
    <Dialog open modalType="alert" onOpenChange={(_, data) => (data.open ? undefined : onStay())}>
      <DialogSurface className={styles.alertSurface} aria-describedby={bodyId}>
        <DialogBody>
          <DialogTitle>Leave this page?</DialogTitle>
          <DialogContent id={bodyId}>
            The token “{name}” is shown only once. After you leave, it can’t be shown again.
          </DialogContent>
          <DialogActions>
            <Button onClick={onLeave}>Leave</Button>
            <Button id={stayId} appearance="primary" onClick={onStay}>
              Stay on this page
            </Button>
          </DialogActions>
        </DialogBody>
      </DialogSurface>
    </Dialog>
  );
}

/**
 * View usage (Notes item 7): the token's facts, its last 20 actions as the audit log records them, with a link to the
 * CI where there is one, and "Open in audit log" for the rest. Focus lands on Close.
 */
function UsagePanel({ token, onClose }: { token: ApiToken; onClose: () => void }) {
  const styles = useStyles();
  const [usage, setUsage] = useState<TokenUsage | null>(null);
  const [failure, setFailure] = useState<ApiError | null>(null);
  const closeId = useId('usage-close');
  const request = useRef(0);
  const now = new Date();

  const load = useCallback(async () => {
    const mine = ++request.current;
    setFailure(null);
    setUsage(null);
    try {
      const { data } = await api<TokenUsage>('GET', `/api/v1/tokens/${token.id}/usage`);
      if (request.current === mine) setUsage(data);
    } catch (error) {
      if (request.current === mine) setFailure(asApiError(error));
    }
  }, [token.id]);

  useEffect(() => {
    void load();
  }, [load]);

  useEffect(() => {
    const timer = window.setTimeout(() => document.getElementById(closeId)?.focus(), 0);
    return () => window.clearTimeout(timer);
  }, [closeId]);

  // The facts as the usage read gives them once it's here (it is the newer read), the list's until then.
  const shown = usage?.token ?? token;
  const soon = expiresSoon(shown, now);
  const auditPath = `/audit?actor=${encodeURIComponent(tokenActor(shown.id))}`;

  let actions: ReactNode;
  if (failure) {
    actions = <ErrorBar keepFocus error={failure} onRetry={() => void load()} message="Couldn’t load the usage." />;
  } else if (!usage) {
    actions = (
      <Skeleton aria-label="Loading the usage" className={styles.usageLoading}>
        {[70, 55, 80, 62].map((width) => (
          <div key={width} className={styles.usageLoadingRow}>
            <span className={styles.loadingStack}>
              <SkeletonItem size={12} />
              <SkeletonItem size={12} className={styles.loadingShort} />
            </span>
            <span className={styles.loadingStack}>
              <SkeletonItem size={12} style={{ width: `${width}%` }} />
              <SkeletonItem size={12} className={styles.loadingHalf} />
            </span>
            <SkeletonItem size={20} />
          </div>
        ))}
      </Skeleton>
    );
  } else if (usage.entries.length === 0) {
    actions = <Text className={styles.secondary}>Not used yet.</Text>;
  } else {
    actions = (
      <>
        <div className={styles.usageBox}>
          <Table size="small">
            <caption className={styles.caption}>The last 20 actions of {shown.name}, newest first</caption>
            <TableHeader>
              <TableRow>
                <TableHeaderCell className={styles.usageTime}>Time (UTC)</TableHeaderCell>
                <TableHeaderCell>Action</TableHeaderCell>
                <TableHeaderCell className={styles.usageOutcome}>Outcome</TableHeaderCell>
              </TableRow>
            </TableHeader>
            <TableBody>
              {usage.entries.map((entry) => (
                <TableRow key={entry.id}>
                  <TableCell className={mergeClasses(styles.usageCell, styles.date)}>
                    <span className={styles.stack}>
                      <span>{utcDate(entry.at)}</span>
                      <span className={styles.secondary}>{utcMinute(entry.at).slice(11, 16)}</span>
                    </span>
                  </TableCell>
                  <TableCell className={styles.usageCell}>
                    <span className={styles.stack}>
                      <span>{entry.label}</span>
                      <UseTarget entry={entry} />
                    </span>
                  </TableCell>
                  <TableCell className={styles.usageCell}>
                    <OutcomeBadge outcome={entry.outcome} />
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </div>
        <Link href={auditPath} className={styles.auditLink} onClick={(event) => followLink(event, auditPath)}>
          <DocumentBulletListClockRegular aria-hidden />
          Open in audit log
        </Link>
      </>
    );
  }

  return (
    <>
      <DrawerHeader>
        <DrawerHeaderTitle
          heading={{ id: 'usage-title', className: styles.panelTitle }}
          action={
            <Button id={closeId} appearance="subtle" aria-label="Close" icon={<DismissRegular />} onClick={onClose} />
          }
        >
          Usage of {shown.name}
        </DrawerHeaderTitle>
      </DrawerHeader>
      <DrawerBody className={styles.panelBody}>
        <dl className={styles.facts}>
          <dt className={styles.term}>Token</dt>
          <dd className={styles.factMono}>{maskedToken(shown.lastFour)}</dd>
          <dt className={styles.term}>Status</dt>
          <dd className={styles.fact}>
            <StatusBadge status={shown.status} />
            {soon ? <SoonBadge text={soon} /> : null}
          </dd>
          <dt className={styles.term}>Scopes</dt>
          <dd className={styles.fact}>
            <Scopes scopes={shown.scopes} />
          </dd>
          <dt className={styles.term}>Created</dt>
          <dd className={styles.fact}>
            <span>
              {utcDate(shown.createdAt)} by <span className={styles.factMono}>{shown.createdBy.userName}</span>
            </span>
          </dd>
          <dt className={styles.term}>Expires</dt>
          <dd className={mergeClasses(styles.fact, styles.date)}>{expiryDate(shown.expiresAt)}</dd>
          <dt className={styles.term}>Last used</dt>
          <dd className={styles.fact}>
            <span>
              {lastUsedText(shown.lastUsedAt, now)}
              {shown.lastUsedAt ? <span className={styles.never}> · {utcMinute(shown.lastUsedAt)}</span> : null}
            </span>
          </dd>
        </dl>
        <section aria-labelledby="usage-heading" aria-busy={!usage && !failure} className={styles.usage}>
          <h3 id="usage-heading" className={styles.usageHeading}>
            Last 20 actions
          </h3>
          {actions}
        </section>
      </DrawerBody>
    </>
  );
}

/** What an action was about: a link to the CI, with its type's icon, where there is one. */
function UseTarget({ entry }: { entry: TokenUse }) {
  const styles = useStyles();
  const target = entry.target;
  if (!target || target.type === 'ApiToken') return null;
  if (target.type === 'Ci' && target.id) {
    const path = `/ci/${target.id}`;
    return (
      <Link href={path} className={styles.ciLink} onClick={(event) => followLink(event, path)}>
        <span className={styles.ciIcon}>
          <TypeIcon type={target.ciType ?? ''} types={null} />
        </span>
        {target.name ?? target.id}
      </Link>
    );
  }
  return target.name ? <span className={styles.secondary}>{target.name}</span> : null;
}
