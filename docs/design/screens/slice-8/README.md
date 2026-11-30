# Slice 8 screens (approved, DEC-048)

API tokens, answering the slice-8 screen handoff (HANDOFF rule 3, `tmp/screen-handoff-slice8.md`):
- screen 18, API tokens (new): the list, Create token, the secret shown once, Revoke, and a token's usage;
- the navigation's Integration group, for Admins only, holding API tokens alone for now;
- a token as who made a change, on screen 16 (Audit log) and screen 5 (a CI's header, its History tab, the edit
  panel's "changed meanwhile" and a relationship's details).

The boards are built on the approved design system (`../../system/`, DEC-039) with the shell and patterns of the
approved slice 3 to 7 screens; the audit log and the CI page are the approved components with a token as who added.

The owner approved them on 2026-11-22 ("A. Approve as drawn (Recommended)"), with the Notes board's 16 defaults and
its design-system changes (DEC-048 item 7). Canvas: https://claude.ai/artifact/QYtrozdmDDxRUzxaWjmgNE (47 boards).

`slice-8-boards.html` is the canvas as the owner saved it on 2026-11-22: one self-contained file that opens in any
browser without the Claude Design runtime, every board in order (SHA-256
`741ae8e25b5dbfb259d51dc386bd5a04d8be53d2bffcec6ddf2a47ce91a4c3f0`). Earlier slices kept each board's `.dc.html`
source instead; the canvas remains the place to change a board.

## The boards

Light at 1440 px unless the title says otherwise.

- 18 · API tokens: all four statuses, "Expires in 9 days", the Last used Tooltip on focus; dark; the row menu of an
  active token (View usage, Revoke…) and of an expired one (View usage only); empty; loading; the list's error.
- Create token: as it opens (90 days, focus in Name); filled with a custom date; "Enter a name." and "Choose at
  least one scope." (light and dark); name taken and date out of range; the request failed.
- Shown once: the dialog closed, focus on the panel's heading; Copy token pressed (Toast "Copied to clipboard",
  Done still disabled); copied and stored, Done enabled (dark).
- Revoke: the confirmation (light and dark); it failed (the MessageBar in the dialog); done (Toast, the row reads
  Revoked).
- View usage: owner sync's last actions (light and dark); a new token, "Not used yet."; loading; error.
- 1024 px: Created by, Created and Last used leave the table; View usage as an overlay drawer. Phone: the table
  scrolls sideways in its box; Create token and View usage take the full width.
- Navigation: an Admin sees Integration › API tokens, an Editor doesn't; below 1100 px the icon rail with its
  Tooltip. An Editor who opens `/api-tokens` gets the existing 403 page.
- 16 · Audit log: filtered to owner sync from "Open in audit log", an entry expanded (light and dark); the new
  action group "API tokens" (created, revoked, used).
- 5 · CI detail: the header and History, "Changed Owner" by owner sync; a token as who, in every place a screen
  names who changed something (light and dark).
- Notes: the details to approve, the design-system changes, the Fluent v9 components.
- Components: the top bar, the navigation with the Integration group, the API tokens page, the dialog "Create
  token", the side panel "Usage of …", the audit log page, the CI detail page and the History tab.

## The Notes board's defaults (approved)

1. Row actions are in the "Actions for …" menu: View usage on every token, Revoke… only on an Active one.
2. "Revoke token" is the Overlays board's dialog: the brand primary button, the consequence in a warning
   MessageBar, focus starting on Cancel (Fluent v9 has no danger button).
3. "Copy token" is confirmed by a Toast "Copied to clipboard"; the button keeps focus.
4. "Expires in N days" from 14 days before, on Active tokens, severe (dark orange) with the Warning icon.
5. A preset counts from the moment of creation; a custom date (tomorrow to 365 days ahead) ends at the end of that
   day, UTC: "Expires 2027-02-20 14:05 UTC", "Expires at the end of 2027-02-20, UTC".
6. Token names are unique among all tokens, revoked and expired ones too, ignoring case and surrounding spaces, and
   up to 100 characters.
7. View usage is a side panel: InlineDrawer from 1100 px, OverlayDrawer below, full width on a phone; the token's
   facts, its last 20 actions and "Open in audit log".
8. A token as who: the Key icon, the name (semibold) and a subtle badge "API token"; in the audit log's Actor column
   the badge leads, as "Person" does; everywhere else it follows the name.
9. No "Bound source" column until collectors exist (slice 13).
10. The design-system additions below.
11. The shown-once panel sits above the table, with a visible label "Token" and a read-only Textarea, so the secret
    wraps on a phone; the new row is highlighted.
12. "Last used" is relative for a day ("9 min ago", "2 h ago"), then a date; "Never" in grey; the UTC time in a
    Tooltip on the focusable time and in the usage panel.
13. With no tokens, the header drops its description and button; the empty block says "No API tokens yet.", the
    description and the one "Create token".
14. Create token's errors appear on submit, under their fields, with focus on the first; "Couldn't create the
    token." is the shared MessageBar with Retry and the reference.
15. Scopes are a 2 × 2 grid of checkboxes (read and write side by side, for CIs and for relationships); the group's
    hint says what no token can reach; one column on a phone.
16. Expired (Clock) and Revoked (Prohibited) are both informative; Active is success.

## Design-system changes this slice needs

- Badge vocabulary: token statuses Active (success, CheckmarkCircle), Expired (informative, Clock), Revoked
  (informative, Prohibited), "Expires in N days" (severe, Warning), all tint with their icon; scopes as subtle badges
  with monospace text; the actor type "API token" beside Person, System and Not signed in.
- Shell navigation: the Integration group, between Inventory and Administration, for Admins only, holding only API
  tokens until the other Integration screens are built.
- Icons: Key (a token, in the navigation and as who), Prohibited (Revoked), Copy, Add.
- Secrets board, "Single value": a visible label "Token", a read-only Textarea, the visible label "Copy token", then
  the checkbox and Done.
- Audit log: the action group "API tokens" (created, revoked, used), the actor type "API token", and a token as a
  Tag "API token: owner sync" in the Actor filter.

## As built, the differences from the boards

- The audit log's filters: Actor is 280 px only while it holds a token's Tag, and Action 250 px only while it holds a
  whole group; otherwise they keep slice 4's 190 and 200 px, so the usual row stays on one line at 1440 px (owner,
  2026-11-23, "A. Wide only while needed …"; DEC-048 item 9). The boards draw three of the seven filters, at the
  wider widths in every state.
- What the whole app builds differently from the design system, and these boards draw too, stays as the rest of
  the app has it and is listed in issue #87, items 8 to 21 (owner, 2026-11-23, "A. Add them to issue #87 …";
  DEC-048 item 10): table headers and field labels in regular weight, error bars without a bold headline and cause,
  Fluent's toast, pill-shaped badges, the shell's padding, the rail on a phone, crumbs without a link rendered as
  buttons, the scrolling box's role, and five older ones in the audit log.
- At 1440 px, the width the boards are drawn at, an audit log row's Actor and Affected cells wrap to two lines (the
  "API token" badge above the key and name), where board 45 draws them on one: the board's table sizes its columns
  to their content, and Fluent's table, used since slice 4, gives every column the same width. People's and CIs'
  rows wrap the same way. It stays with issue #87's table widths (owner, 2026-11-30, "A. Leave it to issue #87
  (Recommended)"; DEC-048 item 13); the browser test measures the row's 6 px gaps in a 1920 px window.
- Two more that are Fluent's own behaviour across the app, deferred with it to issue #87, items 22 and 23 (owner,
  2026-11-30; DEC-048 item 14): on a phone a dialog's buttons stack at full width, where board 29 draws Cancel and
  Create token side by side; a radio's circle sits 12 px from its text, where board 29 draws 6 px.

Where the Notes board or an approved screen and a board's markup differ, the code follows the Notes board or the
screen (owner, 2026-11-23, "A. Keep them as built …"; DEC-048 item 11):
- The usage panel sits beside the table inside the page, under its header, with Fluent's insets, as Users & roles'
  details panel does (Notes item 7: "it matches Users & roles' details panel"); the markup draws it full height at
  the window's edge with 16 px insets.
- A custom expiry date is the browser's date field ("Field + Input type="date"" in the Notes' components), with the
  browser's calendar and date format, as slice 7's dialog (DEC-047 item 10); the markup draws a YYYY-MM-DD text box
  with a calendar button.
- The Actor filter's token is Fluent's TagPicker ("TagPicker (Actor)"): a screen reader hears "API token: owner
  sync" as an option in the list "Chosen actor", removed with Delete or Backspace; the markup draws a chip with its
  own "Remove API token: owner sync" button. The TagPicker shows only while a token is chosen; otherwise the Actor
  field is the Combobox it was.
- A relationship's History entry puts who changed it on a second line, as board 47 draws every entry; board 38
  draws it on one line.
- The shown-once Textarea is out of the Tab order (Notes: "Tab order: Copy token, the checkbox, Done"); the markup
  leaves it a Tab stop.

Where the Notes board and the markup differ the other way:
- The audit log's Actor column shows a token's name in regular weight, after the "API token" badge, as boards 34 to
  36 draw it; Notes item 8 (semibold), which every other place a token is named follows, doesn't fit that column.

Where the boards are silent, the code does this:
- Moving away inside the app while a new token is shown asks "Leave this page?" (an alert dialog, focus on "Stay on
  this page"); a reload or a closed tab gets the browser's own prompt.
- After no answer or a server error, Create token and Revoke token can't know whether the change was made, so the
  shared error bar says "Couldn’t create the token. If the list shows it all the same, revoke it: its secret can’t be
  shown again." and "Couldn’t revoke the token. It may still work: check its status in the list.", and the list
  behind the dialog reads again (the review of PR #91).
- A copy that fails shows an error Toast ("Couldn’t copy to the clipboard. The token is selected, so you can copy
  it yourself.") and selects the token.
- "Expires today" on a token's last day and "Expires in 1 day" the day before, counted in calendar days to the date
  the list shows; "just now" for use within the last minute.
- After Done, focus moves to the new row's "Actions for <name>".
- A field's error goes once that field changes; the others stay until the next submit.
- "Show <name> in API tokens" in an audit entry's details (Admins only) opens that token's usage panel.
- A token is named as who wherever a screen names who, not only where the boards draw it: a retired CI's note, the
  History tab's retired and restored sentences, the edit panels' "saved changes at …", the "This CI changed
  meanwhile" dialog and a past view's "Changed … by". A token the reader can't name reads "An API token".
- The 412 sentence says "saved a change to Owner" for one field (board 38) and "saved changes to Cost centre and
  Backup tier" for several (the slice 5 to 7 boards).
- The audit export dialog lists the filter as "Actor: API token: owner sync"; an `audit.exported` entry's filters
  say "Actor: an API token".
- An "API token used" entry has no request line: part A records only the token's name, and no board expands such an
  entry (board 45's sample data has one).
