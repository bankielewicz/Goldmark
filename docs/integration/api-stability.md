# API stability (US-54)

Scripts, add-ons and other tools talk to Goldmark through `/api/v1`. This page says what that API promises, where
its description is, and how a change to it is checked. It is the policy of US-54; the decisions behind it are in
`docs/DECISIONS.md` (DEC-048).

## The document

`spec/openapi/v1.json` in this repository is the API's description: OpenAPI 3.1, every `/api/v1` operation and the
two health probes (`/health/live`, `/health/ready`). It is generated from the code, never written by hand, and a
running Goldmark doesn't serve it: take it from the release you run (US-50).

For each operation it gives the parameters, the request body, every status the operation can answer with its body,
the response headers that matter (`ETag`, `Location`, `Retry-After`), and who may call it: the operation's
description names the role, and its `security` says whether an API token may call it and with which scope.

## What v1 promises

- **Changes to v1 only add.** A later release may add operations, optional parameters, optional members of a
  request, members of a response, statuses and media types. It doesn't remove or rename an operation, a parameter or
  a member of a response, change a type or a format, make something required that wasn't, or take a value out of a
  list of allowed request values.
- **A breaking change ships only in `/api/v2`**, and `/api/v1` keeps running for at least two minor releases after
  v2 ships.
- **An operation on its way out says so** in every response, errors included, for as long as it still answers, and
  the document marks it `deprecated`. The changelog announces it. The headers:

  ```http
  Deprecation: @1793491200
  Sunset: Sat, 01 May 2027 12:30:15 GMT
  Link: <https://example.com/docs/api-stability>; rel="deprecation"
  ```

  `Deprecation` is when it was deprecated (RFC 9745: `@` and a Unix time), `Sunset` when it stops answering
  (RFC 8594), `Link` where to read what replaces it; `Sunset` and `Link` are there when there is a date or a page
  to give. No v1 operation is deprecated today.

## What a client must do

- **Ignore members you don't know.** A response may gain members in any release.
- **Treat a value you don't know as "something else", not as an error.** Where the document lists a response
  member's values (an audit entry's outcome, a history entry's kind), the list is this release's. A new value is
  reviewed as a breaking change before it ships (below), so it is rare, but v1 doesn't promise it never happens.
  Where the document gives no list (an audit action's code, a Problem Details `code`), new values arrive with new
  features.
- **Act on `status` and `code`, never on text.** Every error is Problem Details (RFC 9457,
  `application/problem+json`) whatever the request's `Accept` says. `code` is Goldmark's stable reason
  (`not-found`, `validation`, `retired`, `rate-limited`, `unreadable-request` for a body that isn't JSON of the
  right shape, …), and with `validation` the member `errors` holds each field's error codes. `title` and `detail` are for people and may be reworded. New codes may be added.
- **Send numbers of a CI as you like, read them as text.** A number attribute's value comes back as a decimal string
  with every digit as stored (`"12.50"`), never a JSON number; a request may send a JSON number or a decimal string
  (DEC-044 item 12).
- **Read times as UTC, send them with their zone.** Every time in a response is ISO 8601 in UTC. A time in a
  request is never taken as local: `asOf` needs a `Z`, the audit log's `from` and `to` a `Z` or an offset
  (`2026-10-20T08:00:00+02:00`); anything else is 400.
- **Change a resource with its ETag.** A CI, a relationship and a type's definition come with an `ETag`; send it back
  in `If-Match` with the change. Without it the answer is 428, with a stale one 412: read the resource again.

## Signing in: a session or an API token

A browser uses a session: the cookie that signing in sets, and for every change the anti-forgery header
`X-Goldmark-Antiforgery` with the token from `GET /api/v1/auth/antiforgery`.

A script uses an API token (US-06), which an Admin creates on the API tokens screen (`/api-tokens`) and sees once:

```http
GET /api/v1/cis?q=erp HTTP/1.1
Authorization: Bearer sxt_…
```

- A request with `Authorization: Bearer sxt_…` is a token's request: its cookies are ignored, and it needs no
  anti-forgery header on the operations a token reaches. Anything else in that header (a proxy's own bearer token,
  Basic, Negotiate) leaves the request to its session.
- A token reaches only the operations that name one of its scopes:

  | Scope | Operations |
  |---|---|
  | `cis:read` | Search and read CIs, a CI's history, the CI types |
  | `cis:write` | Create, change (PUT or PATCH), retire and restore a CI |
  | `relationships:read` | A CI's relationships and redundancy groups, one relationship, the graph and its export |
  | `relationships:write` | Add, change and delete a relationship |

  Users, types, the audit log and the tokens themselves stay with signed-in people.
- Every token expires: 30, 90 or 180 days after it was made, or at the end (UTC) of a date up to 365 days ahead,
  so after a little under 366 days at most.
- A token stops at once when it is revoked, or when the Admin who made it is disabled or loses the Admin role.
  Locking that Admin's account ends their sessions and leaves the tokens working: to stop them, disable the account
  or revoke the tokens.
- A wrong, expired or revoked token is 401 with `WWW-Authenticate: Bearer error="invalid_token"`, whatever cookie
  comes with it, one mistyped after `sxt_` included; a token without
  the operation's scope is 403 with `error="insufficient_scope"`.
- Each token may make a number of requests a minute (600 unless the installation sets
  `Goldmark:Api:TokenRequestsPerMinute`). Past it the answer is 429 with code `rate-limited` and `Retry-After`, the
  seconds to wait.

## For contributors: how a change to the API is checked

Three checks keep the document, the API and this policy together (DEC-048 items 1 to 3):

1. **The document is the one the code renders.** The test `ApiDocumentTests` renders it from the in-process host and
   fails when it differs from `spec/openapi/v1.json`. After a change to an endpoint, run
   `tools/openapi/update-document.sh`, read the diff and commit it with the change.
2. **Every response in the tests keeps the document.** Both test projects check each response of the API against
   the committed document: the operation, the status, the media type, the body against its schema, the required
   headers. Here the check is stricter than a client: a member the schema doesn't declare fails the test, so the
   document can't lag behind the API. The validator is in the repository (`tools/openapi/Goldmark.OpenApi`); it
   implements the JSON Schema keywords the document uses and refuses any other, so a new keyword in the document
   fails loudly until the validator learns it. A test's own endpoint is marked `OutsideTheContract`.
3. **CI fails on a breaking change nobody accepted.** `tools/openapi/check-breaking.sh <base-revision>` compares
   the document in the working tree with the base revision's, as a client written against the base would see it,
   and CI's .NET job runs it against the pull request's base. It exits 0 when nothing breaks, 1 with one line per
   breaking change, and 2 when it can't judge (an unknown revision, or a construct it doesn't understand, which it
   refuses by name instead of passing). Added operations, optional inputs and response members, descriptions,
   tags and `deprecated` never fail it. A new allowed value in a response list does: a client generated from the
   document may refuse a value it doesn't know.

### Accepting a breaking change

A change the check names is decided when the work is planned, not when the pull request is open: the approved plan
of the work says which changes to the API it makes, and a change the plan doesn't specify fails the pull request
(DEC-048 item 12). Accepting one is the owner's decision, one change at a time. The check prints each change with a
stable ID, the SHA-256 of the base document, and an entry ready to paste:

```text
BREAKING	response-property-removed schema:CiDetail $.name	…
```

The owner's entry goes into `spec/openapi/accepted-breaking-changes.json`, in the same pull request:

```json
[
  {
    "id": "response-property-removed schema:CiDetail $.name",
    "base": "<the SHA-256 the check printed>",
    "plan": "The slice 13 plan, \"API changes\": the scope ingest:write",
    "reason": "Why the owner accepts it, and what clients were told.",
    "date": "2026-12-01"
  }
]
```

`plan` is where the approved plan specifies the change; an entry without it is refused. An entry accepts exactly
that change against exactly that base document, so it can't accept a later one: once
`main` holds another document, the check lists the entry as stale (it no longer counts and doesn't fail the run) and
it can be deleted. If `main`'s document changes between the review and the merge, the entry needs the new base's
hash, which means looking at the change again. A change in a schema that many operations share is one finding, named
by the schema, and one entry accepts it for all of them.
