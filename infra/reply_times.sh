#!/usr/bin/env bash
# Where each reply's time went, from a text reaching Twilio to the reply being delivered: Twilio's
# timestamps and segment counts, the webhook and the processor's timing line from the function
# logs (Flex's, or the container app's before 2026-12-06), and Flex cold starts. Times and counts
# only, never a message's text; see reply_times.py for what each column is.
#
#   ./infra/reply_times.sh                              # the last 7 days
#   ./infra/reply_times.sh 30                           # the last 30
#   ./infra/reply_times.sh 30 2026-12-05T20:49:51Z      # split before and after a moment (the cutover)
set -euo pipefail
cd "$(dirname "$0")/.."

prefix="${ANCELA_RESOURCE_PREFIX:?ANCELA_RESOURCE_PREFIX is not set}"
group="${ANCELA_RESOURCE_GROUP:?ANCELA_RESOURCE_GROUP is not set}"

dotnet user-secrets list --json --project Ancela.AppHost | sed '/^\/\/BEGIN$/d; /^\/\/END$/d' |
    python3 -I infra/reply_times.py "${1:-7}" "${2:-}" "$prefix" "$group"
