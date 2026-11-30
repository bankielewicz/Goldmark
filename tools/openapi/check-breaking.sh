#!/usr/bin/env bash
# Breaking-change check of the OpenAPI document (US-54, DEC-048 item 3). Compares spec/openapi/v1.json in the working
# tree with the same file at a base revision, as a client written against the base would see it, and fails on any
# breaking change the owner hasn't accepted.
#
# Usage: tools/openapi/check-breaking.sh <base-revision>
#
# Exit codes:
#   0  no unaccepted breaking change; also when the base revision has no document yet (it says so; the document is still read)
#   1  unaccepted breaking changes, each on its own line: BREAKING, a tab, the stable ID, a tab, a sentence
#   2  a usage error, a revision that can't be resolved (a shallow clone needs fetch-depth: 0), an unreadable input, or
#      a construct the checker doesn't understand (it refuses, naming the keyword and its JSON pointer, instead of
#      passing). Any other status of the checker, a crash included, is reported as 2.
#
# Breaking (the ID's first word): an operation removed or its method or path changed (operation-removed); a changed
# operationId; a parameter removed, made required or added as required; a request body removed, made required or added as
# required, or a request media type removed; in a request, a schema narrowed (a property removed or made required, a type
# or format changed, an enum added or a value removed, a bound tightened, a default changed, a union alternative no longer
# accepted); in a response, a status, media type, header or property removed, a header or property no longer always there,
# a value that may now be null, a type or format changed, an enum value added or the enum dropped, a bound loosened, a union
# alternative added; a security requirement tightened (a scope, a scheme or an alternative asked for that wasn't); a security
# scheme removed or changed. Not breaking: additions, descriptions, tags, examples, `deprecated` and `x-` extensions.
# Schemas are compared through $ref by what they hold, never by component name; a change in a component shared by many
# operations is one finding, named by the component (schema:Name) with the instance path inside it.
#
# spec/openapi/accepted-breaking-changes.json lists the changes the owner reviewed and accepted: a JSON array of objects
# with exactly these members, all non-empty strings:
#   "id"      the change's ID, copied from the check's output
#   "base"    the SHA-256 of the base document it was reviewed against: `git show <base>:spec/openapi/v1.json | sha256sum`
#             (the check prints it, with an entry to paste for every unaccepted change)
#   "plan"    where the approved plan of the work specifies this change: the plan document and its section. A change
#             no approved plan asked for has nothing to name here, so it isn't accepted and the pull request fails
#   "reason"  why the owner accepts it
#   "date"    the day of the review, yyyy-MM-dd
# An entry only accepts the exact ID for exactly that base document, so an old entry can never accept a later change; when
# the base moves on, the check lists the entry as stale and doesn't fail on it. A malformed list is exit 2.
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."
document=spec/openapi/v1.json
accepted=spec/openapi/accepted-breaking-changes.json
checker=tools/openapi/Goldmark.OpenApi.Check
dll="${checker}/bin/Release/net10.0/Goldmark.OpenApi.Check.dll"

fail() { echo "check-breaking: FAIL: $*" >&2; exit 2; }

(($# == 1)) && [[ -n "$1" ]] || fail "usage: tools/openapi/check-breaking.sh <base-revision>"
base="$1"

git rev-parse --verify --quiet "${base}^{commit}" >/dev/null \
  || fail "'${base}' is not a revision of this repository (in CI the checkout needs fetch-depth: 0)"

scratch="$(mktemp -d)"
trap 'rm -rf "${scratch}"' EXIT

base_file="-"
if git cat-file -e "${base}:${document}" 2>/dev/null; then
  git show "${base}:${document}" > "${scratch}/base.json"
  base_file="${scratch}/base.json"
fi

# The build output of `dotnet build Goldmark.slnx -c Release` is used as it is, unless a source is newer than it.
if [[ ! -f "${dll}" ]] || [[ -n "$(find tools/openapi/Goldmark.OpenApi "${checker}" -name '*.cs' -not -path '*/obj/*' -not -path '*/bin/*' -newer "${dll}" -print -quit)" ]]; then
  dotnet build "${checker}" -c Release --nologo -v quiet >&2 || fail "building the checker failed"
fi

status=0
dotnet "${dll}" "${base_file}" "${document}" "${accepted}" || status=$?
case "${status}" in
  0 | 1) exit "${status}" ;;
  *) fail "the checker ended with status ${status}" ;;
esac
