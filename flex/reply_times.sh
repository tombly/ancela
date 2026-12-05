#!/usr/bin/env bash
# How long Ancela took to answer each text, from Twilio's own timestamps: a text's arrival to the
# first reply to the same number. That is the wait the sender feels, whichever host answered, so
# it compares the container app with the Flex trial. Prints times only, never a message's text.
#
#   ./flex/reply_times.sh            # the last 30 days
#   ./flex/reply_times.sh 7          # the last 7
#   ./flex/reply_times.sh 14 2026-12-06T00:00:00Z   # 14 days, split before and after a moment
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet user-secrets list --json --project Ancela.AppHost | sed '/^\/\/BEGIN$/d; /^\/\/END$/d' |
    python3 -I -c '
import base64, json, statistics, sys, urllib.parse, urllib.request
from datetime import datetime, timedelta, timezone
from email.utils import parsedate_to_datetime

days = int(sys.argv[1]) if len(sys.argv) > 1 else 30
split = datetime.fromisoformat(sys.argv[2].replace("Z", "+00:00")) if len(sys.argv) > 2 else None
values = json.loads(sys.stdin.read())
sid, token = values["Parameters:twilio-account-sid"], values["Parameters:twilio-auth-token"]
agent = values["Parameters:twilio-phone-number"]
auth = {"Authorization": "Basic " + base64.b64encode(f"{sid}:{token}".encode()).decode()}
since = (datetime.now(timezone.utc) - timedelta(days=days)).strftime("%Y-%m-%d")

def messages(direction):
    query = urllib.parse.urlencode({direction: agent, "DateSent>": since, "PageSize": 1000})
    url = f"https://api.twilio.com/2010-04-01/Accounts/{sid}/Messages.json?{query}"
    while url:
        page = json.load(urllib.request.urlopen(urllib.request.Request(url, headers=auth)))
        for m in page["messages"]:
            # date_created: when Twilio took the text in, or when Ancela asked it to send one.
            yield parsedate_to_datetime(m["date_created"]), m["from"] if direction == "To" else m["to"]
        url = "https://api.twilio.com" + page["next_page_uri"] if page.get("next_page_uri") else None

incoming = sorted(messages("To"))
outgoing = sorted(messages("From"))

# A reply is the first text to the same number after it wrote, before it writes again, within
# 5 minutes; texts Ancela starts (reminders, tasks) have no text before them and are left out.
pairs = []
for i, (at, number) in enumerate(incoming):
    next_in = next((t for t, n in incoming[i + 1:] if n == number), None)
    reply = next((t for t, n in outgoing if n == number and t >= at and (next_in is None or t < next_in)), None)
    if reply and reply - at <= timedelta(minutes=5):
        pairs.append((at, (reply - at).total_seconds()))

def summary(label, waits):
    if not waits:
        print(f"{label}: no replies")
        return
    waits = sorted(waits)
    p90 = waits[min(len(waits) - 1, int(len(waits) * 0.9))]
    print(f"{label}: {len(waits)} replies, median {statistics.median(waits):.0f} s, p90 {p90:.0f} s, max {waits[-1]:.0f} s")

for at, wait in pairs:
    side = "" if split is None else ("  after" if at >= split else "  before")
    stamp = at.astimezone().strftime("%Y-%m-%d %H:%M")
    print(f"{stamp}  {wait:5.0f} s{side}")
print()
if split is None:
    summary(f"last {days} days", [w for _, w in pairs])
else:
    summary("before", [w for a, w in pairs if a < split])
    summary("after ", [w for a, w in pairs if a >= split])
' "$@"
