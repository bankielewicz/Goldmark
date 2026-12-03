#!/usr/bin/env bash
# Rewrites spec/openapi/v1.json, the committed OpenAPI 3.1 document of /api/v1 and the health probes (US-50,
# DEC-048 item 1), from the API as it is built now. The document is never served: the in-process test
# ApiDocumentTests renders it from the test host and fails when it differs from the committed file; with
# GOLDMARK_UPDATE_OPENAPI=1 that test writes the file instead, which is all this script does. Review the
# diff and commit it with the change that caused it; CI's breaking-change check
# (tools/openapi/check-breaking.sh) then compares it with the base revision's (US-54).
#
# Usage: tools/openapi/update-document.sh
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

dotnet build tests/Goldmark.Api.Tests -c Release
GOLDMARK_UPDATE_OPENAPI=1 dotnet test --project tests/Goldmark.Api.Tests -c Release --no-build \
  --filter-method 'Goldmark.Api.Tests.ApiDocumentTests.The_committed_document_is_the_one_the_API_renders'
git diff --stat -- spec/openapi/v1.json
