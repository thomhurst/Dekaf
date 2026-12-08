#!/usr/bin/env bash
# Review-posting helper for the Claude Code Review workflow.
#
# The publishing job supplies the verified target and passes the action's
# structured output as a literal argument. The Python helper reads the review and
# verdict fields, writes the verdict marker and records the URL returned by GitHub.
#
# Usage:
#   pr-review-comment.sh '{"review": "<markdown>", "verdict": "CLEAR"}'
set -euo pipefail

: "${PR_NUMBER:?PR_NUMBER must be set by the workflow}"
: "${GH_REPO:?GH_REPO must be set by the workflow}"

: "${REVIEW_RECEIPT:?REVIEW_RECEIPT must be set by the workflow}"

python3 "$(dirname -- "$0")/pr_review_comment.py" post "${1:-}"
