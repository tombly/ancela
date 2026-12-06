"""Where each reply's time went, from Send to delivered. Run by reply_times.sh, which pipes in the
AppHost's user secrets (for Twilio's credentials); prints times and counts only, never text.

Each text Ancela answered, lined up from three sources by time:
  Twilio          when it took the text in, when Ancela handed it the reply, when the carrier
                  reported the reply delivered, and the reply's segment count
  function logs   when the webhook ran and for how long, and the processor's timing line
                  (MessageTimings): queue wait, prepare, model, tools, save, send, other
                  Flex: FunctionAppLogs; the container app (until 2026-12-06):
                  ContainerAppConsoleLogs_CL, whose times are batch times, so its
                  webhook start is left out
  cold starts     a Flex host that started just before the webhook or the processor ran
The phone's own leg (Send to Twilio) and the last hop (delivered to on screen) are not visible.
"""

import base64
import json
import re
import statistics
import subprocess
import sys
import urllib.parse
import urllib.request
from datetime import datetime, timedelta, timezone
from email.utils import parsedate_to_datetime

days = int(sys.argv[1]) if len(sys.argv) > 1 else 7
split = datetime.fromisoformat(sys.argv[2].replace("Z", "+00:00")) if sys.argv[2] else None
prefix, group = sys.argv[3], sys.argv[4]
secrets = json.loads(sys.stdin.read())

# --- Twilio ---------------------------------------------------------------------------------

sid, token = secrets["Parameters:twilio-account-sid"], secrets["Parameters:twilio-auth-token"]
agent = secrets["Parameters:twilio-phone-number"]
auth = {"Authorization": "Basic " + base64.b64encode(f"{sid}:{token}".encode()).decode()}
since = datetime.now(timezone.utc) - timedelta(days=days)


def twilio_messages(direction):
    query = urllib.parse.urlencode({direction: agent, "DateSent>": since.strftime("%Y-%m-%d"), "PageSize": 1000})
    url = f"https://api.twilio.com/2010-04-01/Accounts/{sid}/Messages.json?{query}"
    while url:
        page = json.load(urllib.request.urlopen(urllib.request.Request(url, headers=auth)))
        for m in page["messages"]:
            yield {
                "at": parsedate_to_datetime(m["date_created"]),
                "number": m["from"] if direction == "To" else m["to"],
                # A delivered message's last update is the carrier's delivery report.
                "delivered": parsedate_to_datetime(m["date_updated"]) if m["status"] == "delivered" else None,
                "segments": int(m["num_segments"] or 0),
            }
        url = "https://api.twilio.com" + page["next_page_uri"] if page.get("next_page_uri") else None


incoming = sorted(twilio_messages("To"), key=lambda m: m["at"])
outgoing = sorted(twilio_messages("From"), key=lambda m: m["at"])

# A reply is the first text to the same number after it wrote, before it writes again, within
# 5 minutes; texts Ancela starts (reminders, tasks) have no text before them and are left out.
replies = []
for i, text in enumerate(incoming):
    next_in = next((m["at"] for m in incoming[i + 1:] if m["number"] == text["number"]), None)
    reply = next((m for m in outgoing if m["number"] == text["number"] and m["at"] >= text["at"]
                  and (next_in is None or m["at"] < next_in)), None)
    if reply and reply["at"] - text["at"] <= timedelta(minutes=5):
        replies.append({"in": text["at"], "out": reply["at"], "delivered": reply["delivered"],
                        "segments": reply["segments"]})

# --- Function logs --------------------------------------------------------------------------


workspace = None


def law(query):
    global workspace
    workspace = workspace or subprocess.run(
        ["az", "monitor", "log-analytics", "workspace", "show", "-g", group, "-n", f"{prefix}-law",
         "--query", "customerId", "-o", "tsv"], capture_output=True, text=True, check=True).stdout.strip()
    result = subprocess.run(
        ["az", "monitor", "log-analytics", "query", "-w", workspace, "--analytics-query", query, "-o", "json"],
        capture_output=True, text=True, check=True)
    return json.loads(result.stdout)


def utc(value):
    # Log Analytics gives seven digits of a second; fromisoformat takes up to six before 3.11.
    return datetime.fromisoformat(re.sub(r"(\.\d{6})\d+", r"\1", value.replace("Z", "+00:00")))


window = f"ago({days + 1}d)"
flex_rows = law(f"""
    FunctionAppLogs | where TimeGenerated > {window}
    | where FunctionName in ('Functions.IncomingSms', 'Functions.ChatQueueProcessor') or Message startswith 'Starting Host'
        or Message has ' timings: '
    | where Message startswith 'Executing ' or Message startswith 'Executed ' or Message has ' timings: '
        or Message startswith 'Starting Host'
    | project TimeGenerated, FunctionName, HostInstanceId, Message""")
container_rows = law(f"""
    ContainerAppConsoleLogs_CL | where TimeGenerated > {window}
    | where Log_s has "Executed 'Functions.IncomingSms'" or Log_s has "Executed 'Functions.ChatQueueProcessor'"
        or Log_s has ' timings: '
    | project TimeGenerated, Message = Log_s""")

TIMINGS = re.compile(
    r"timings: queued (?P<queued>\d*) ms, prepare (?P<prepare>\d+) ms, model (?P<model>\d+) ms in (?P<requests>\d+) "
    r"requests, tools (?P<tools>\d+) ms in (?P<calls>\d+) calls, save (?P<save>\d+) ms, send (?P<send>\d+) ms, "
    r"other (?P<other>\d+) ms, total (?P<total>\d+) ms; message (?P<nth>\d+) in a process up (?P<up>\d+) s")
DURATION = re.compile(r"Duration=(\d+)ms")


def events(rows, host):
    out = []
    for r in rows:
        message = r["Message"]
        e = {"at": utc(r["TimeGenerated"]), "host": host, "fn": (r.get("FunctionName") or "").removeprefix("Functions."),
             "instance": r.get("HostInstanceId") or ""}
        if " timings: " in message and (m := TIMINGS.search(message)):
            e["kind"], e["timings"] = "timings", {k: (int(v) if v else None) for k, v in m.groupdict().items()}
        elif message.startswith("Starting Host"):
            e["kind"] = "host-start"
        elif "Executing " in message[:20]:
            e["kind"] = "start"
        elif "Executed " in message[:20] or "Executed '" in message:
            e["kind"] = "end"
            e["fn"] = e["fn"] or ("IncomingSms" if "IncomingSms" in message else "ChatQueueProcessor")
            d = DURATION.search(message)
            e["ms"] = int(d.group(1)) if d else None
        else:
            continue
        out.append(e)
    return out


log = sorted(events(flex_rows, "flex") + events(container_rows, "container"), key=lambda e: e["at"])


def first(kind, fn, after, before, host=None):
    return next((e for e in log if e["kind"] == kind and (not fn or e["fn"] == fn) and after <= e["at"] <= before
                 and (host is None or e["host"] == host)), None)


def started_before(at):
    # The latest: the webhook's own host may have started in the same 30 s.
    hosts = [e for e in log if e["kind"] == "host-start" and e["host"] == "flex"
             and at - timedelta(seconds=30) <= e["at"] <= at]
    return hosts[-1] if hosts else None


for r in replies:
    # Log times are to the second (Flex) or a batch's time (container), so allow some slack.
    webhook = first("end", "IncomingSms", r["in"] - timedelta(seconds=2), r["out"] + timedelta(seconds=2))
    r["host"] = webhook["host"] if webhook else "?"
    r["webhook_ms"] = webhook.get("ms") if webhook else None
    start = first("start", "IncomingSms", r["in"] - timedelta(seconds=2), r["out"], host="flex")
    r["to_app"] = (start["at"] - r["in"]).total_seconds() if start else None
    timing = first("timings", "", r["in"], r["out"] + timedelta(seconds=10))
    r["t"] = timing["timings"] if timing else None
    # A Flex host that started in the 30 s before the webhook or the processor ran: a cold start.
    r["cold"] = []
    if start:
        hook_host = started_before(start["at"])
        if hook_host:
            r["cold"].append("webhook")
        processor = first("start", "ChatQueueProcessor", start["at"], r["out"], host="flex")
        queue_host = started_before(processor["at"]) if processor else None
        if queue_host and (hook_host is None or queue_host["instance"] != hook_host["instance"]):
            r["cold"].append("queue")

# --- Report ---------------------------------------------------------------------------------


def s(value, scale=1.0, unit=""):
    return "-" if value is None else f"{value / scale:.1f}{unit}"


print("Times in seconds. app = Twilio took the text in -> Ancela handed it the reply; deliver = reply handed")
print("to Twilio -> carrier reports delivered. Inside app: to-app = Twilio -> webhook running (Flex only),")
print("queue = waiting for the processor, then prepare / model (requests) / tools (calls) / save / send / other.")
print()
print(f"{'when':16} {'host':16} {'cold':13} {'to-app':>6} {'hook':>5} {'queue':>6} {'prep':>5} {'model':>10} "
      f"{'tools':>9} {'save':>5} {'send':>5} {'other':>5} | {'app':>5} {'deliver':>11} | {'total':>5}")
for r in replies:
    t = r["t"] or {}
    model = f"{s(t.get('model'), 1000)} ({t['requests']})" if t else "-"
    tools = f"{s(t.get('tools'), 1000)} ({t['calls']})" if t else "-"
    app = (r["out"] - r["in"]).total_seconds()
    deliver = (r["delivered"] - r["out"]).total_seconds() if r["delivered"] else None
    total = (r["delivered"] - r["in"]).total_seconds() if r["delivered"] else None
    side = "" if split is None else (" after" if r["in"] >= split else " before")
    print(f"{r['in'].astimezone().strftime('%m-%d %H:%M:%S'):16} {r['host'] + side:16} {','.join(r['cold']) or '-':13} "
          f"{s(r['to_app']):>6} {s(r['webhook_ms'], 1000):>5} {s(t.get('queued'), 1000):>6} {s(t.get('prepare'), 1000):>5} "
          f"{model:>10} {tools:>9} {s(t.get('save'), 1000):>5} {s(t.get('send'), 1000):>5} {s(t.get('other'), 1000):>5} | "
          f"{app:5.0f} {s(deliver):>6} ({r['segments']:2}) | {s(total):>5}")


def summary(label, rows):
    if not rows:
        return
    def med(values):
        values = [v for v in values if v is not None]
        return f"{statistics.median(values):.0f}" if values else "-"
    app = [(r["out"] - r["in"]).total_seconds() for r in rows]
    deliver = [(r["delivered"] - r["out"]).total_seconds() if r["delivered"] else None for r in rows]
    total = [(r["delivered"] - r["in"]).total_seconds() if r["delivered"] else None for r in rows]
    print(f"{label:28} {len(rows):3} replies   median app {med(app)} s, deliver {med(deliver)} s, total {med(total)} s;"
          f" max app {max(app):.0f} s")


print()
groups = {}
for r in replies:
    key = r["host"] + (" cold" if r["cold"] else "") + ("" if split is None else (" after" if r["in"] >= split else " before"))
    groups.setdefault(key, []).append(r)
for key in sorted(groups):
    summary(key, groups[key])
summary("all", replies)
