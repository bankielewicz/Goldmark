import { Badge, makeStyles, mergeClasses, tokens } from '@fluentui/react-components';
import { KeyRegular } from '@fluentui/react-icons';
import type { ReactNode } from 'react';

import type { ChangedBy } from './inventory';

const useStyles = makeStyles({
  who: {
    display: 'inline-flex',
    alignItems: 'center',
    columnGap: tokens.spacingHorizontalSNudge,
    flexWrap: 'wrap',
  },
  name: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: tokens.spacingHorizontalXS,
    fontWeight: tokens.fontWeightSemibold,
    color: tokens.colorNeutralForeground1,
    overflowWrap: 'anywhere',
  },
  flatName: { gap: tokens.spacingHorizontalSNudge },
  plainName: { fontWeight: tokens.fontWeightRegular, color: 'inherit' },
  icon: { flexShrink: 0, fontSize: '16px', color: tokens.colorNeutralForeground2 },
  badge: { whiteSpace: 'nowrap' },
});

/**
 * A change made with an API token (DEC-048; the slice 8 Notes board, item 8): the Key icon, the token's name in
 * semibold and a subtle "API token" badge after it, never the Admin who created the token. The key is decorative, so a
 * screen reader hears "owner sync, API token". A revoked or expired token keeps its name. `plain` leaves the name in
 * the surrounding weight, as the audit log's Actor column has it after its type badge. The key is 4 px from the name;
 * `flat` makes it 6 px, as the boards draw the key, the name and what follows as one row: an audit entry's Actor and
 * Affected, the History tab's entries and its "by …".
 */
export function TokenName({
  name,
  badge = true,
  plain = false,
  flat = false,
}: {
  name: string | null;
  badge?: boolean;
  plain?: boolean;
  flat?: boolean;
}) {
  const styles = useStyles();
  return (
    <span className={styles.who}>
      <span className={mergeClasses(styles.name, flat && styles.flatName, plain && styles.plainName)}>
        <KeyRegular aria-hidden className={styles.icon} />
        {name ?? 'An API token'}
      </span>
      {badge ? (
        <Badge appearance="tint" color="subtle" className={styles.badge}>
          API token
        </Badge>
      ) : null}
    </span>
  );
}

/** Whether a change was made with an API token. */
export function isToken(by: ChangedBy | null | undefined): by is ChangedBy & { kind: 'token' } {
  return by?.kind === 'token';
}

/**
 * Who changed a CI or a relationship, to start a sentence ("… saved changes at 08:14 UTC"): a person's name as text,
 * `fallback` when there is none, or a token as {@link TokenName}.
 */
export function ChangedByName({ by, fallback }: { by: ChangedBy | null | undefined; fallback: string }): ReactNode {
  if (isToken(by)) return <TokenName name={by.name ?? null} />;
  return by?.displayName ?? fallback;
}
