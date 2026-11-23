# Goldmark design system (approved, DEC-039)

The base for every screen handoff (HANDOFF rules 3 and 4). Approved by the owner on
2026-10-20 as published on the Claude Design canvas
https://claude.ai/artifact/7xy5Ar6Ag7yKpAHYnXMdxg. These files are the canvas's source: like the
mockups in `../screens/`, they need the Claude Design runtime and render unstyled when opened
directly. `canvas.json` is the canvas index (board positions and titles).

| Board | File |
|---|---|
| Tokens · colour (brand ramp, brand tokens, status, neutrals) | `Main.dc.html` |
| Tokens · type, spacing, shape, elevation, density | `Foundations.dc.html` |
| App shell (component used by the five shell boards) | `Shell.dc.html`, `ShellDark.dc.html`, `Shell1024.dc.html`, `Shell1024Overlay.dc.html`, `ShellSparse.dc.html` |
| Patterns | `DataTable.dc.html`, `Forms.dc.html`, `Overlays.dc.html`, `Feedback.dc.html`, `States.dc.html` (supersedes `../screens/00-SharedStates.dc.html`), `Secrets.dc.html`, `Badges.dc.html`, `Unauthenticated.dc.html` |
| Reference | `Accessibility.dc.html`, `ComponentMap.dc.html` (element → Fluent v9 component, deviations, changes to the mockups) |

Slice 7 (DEC-047 item 10; the owner approved the changes with the slice 7 boards on 2026-11-19) filled the
As-of slot and its state, published as canvas version `1795124389-026c`: the Shell's top bar holds the As-of
control ("As of: Now", "Now" on the rail); the States board's "As of" is the amber banner (warning intent, the
clock-arrow icon, the local-time hint, a 28 px "Return to now"; it was drawn grey, info); the Badges board's
vocabulary adds the history's subtle badges (Added, Removed, Changed, Attribute deleted, Deleted since, Ended since,
Shown above); the Component map names the control and the History tab's icons. The slice 7 boards
(`../screens/slice-7/`) draw them in place.

Slice 8 (DEC-048 item 7; the owner approved the changes with the slice 8 boards on 2026-11-22) adds API tokens: the
Badges board's rows for a token's status (Active success with CheckmarkCircle, Expired and Revoked informative with
Clock and Prohibited, "Expires in N days" severe with Warning), its scopes (subtle, monospace) and the actor type
"API token" beside Person, System and Not signed in; the Shell board's nav of the screens built, where the
Integration group shows for Admins only, between Inventory and Administration, holding API tokens alone (the key)
until the other Integration screens are built; the Secrets board's single value as shipped (a visible label
"Token", a read-only Textarea, "Copy token", then the checkbox and Done); and in the Component map the icons Key,
Prohibited, Copy and Add, a token as who made a change, and the audit log's group "API tokens", actor type and
Actor filter Tag. They are not yet published to the canvas. The slice 8 boards (`../screens/slice-8/`) draw them in
place.

Token values and contrast ratios were read from the installed `@fluentui/react-components` 9.74.9
themes and component source, not typed from memory. When a board changes, edit the file here and
publish it to the canvas; if someone edits the canvas, pull the file back here first.
