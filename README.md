# Ancela

Ancela is an experimental, single-owner AI assistant you talk to by text message.
Send it an SMS and it can manage your calendar and email, track to-dos and projects,
look things up on the web, watch for conditions and remind you — acting on your behalf
across the real-world services it's connected to.

> **Experimental personal project, not a product.** It's wired to one owner's accounts
> and makes deliberate trust trade-offs (see [Security & trust model](#security--trust-model))
> that only make sense for a personal, self-hosted deployment.

## What it can do

You interact entirely over SMS. Under the hood the assistant has a set of capabilities:

- **Calendar & email** — read your calendar, create events (each once you confirm it), read your inbox (text attachments too, such as a CSV export or a DMARC report), mark emails read and move them to the trash, and send mail (all iCloud's, over IMAP, SMTP and CalDAV).
- **Contacts** — look up people's details from your address book.
- **Money** — check account balances and recent transactions (via YNAB).
- **Memory** — remember facts about you and keep a shared list of to-dos. It also keeps instructions for how to behave with you from now on (a persona, what to call you, a preference).
- **Projects** — longer-lived workspaces for bigger efforts, with freeform notes and trackable, categorized entries (a trip, a list to work through over time, ideas to collect).
- **Reminders** — schedule a one-time SMS reminder for a specific time.
- **Standing rules** — watch a recurring condition on a timer and notify you when it's met.
- **Scheduled tasks** — run a recurring action on a clock schedule and report back (e.g. a daily calendar summary).
- **Web** — search the web and fetch page content to answer questions, and look up who holds an IP address in the internet registries.
- **reMarkable** — send a document, or a whole email as a PDF, to your reMarkable tablet (owner only).

### Example prompts

```
hello ancela                                    ← start a session
Remember that my favorite color is blue
Add a to-do: buy milk, eggs, and bread
What's on my calendar tomorrow?
Create a lunch with Sarah next Friday at 1 PM
Any new emails? Reply to Sarah that I'm running late
What's John's email address?
How much is in my checking account?
Remind me to call the dentist at 9am Monday
Every morning at 7, text me my calendar for the day
Let me know if I get an email from the landlord
Every morning at 8, summarize yesterday's DMARC reports, then trash them
Start a project for our backpacking trip and add a packing list
From now on, answer like HAL 9000
```

## Architecture

Ancela is a .NET application on Azure Functions (Flex Consumption), run locally with [Aspire](https://learn.microsoft.com/dotnet/aspire/).

The message flow:

1. A user texts the assistant's **Twilio** number.
2. Twilio posts the message to an **Azure Functions** HTTP trigger, which enqueues it to **Azure Service Bus** and returns immediately.
3. A queue processor picks up the message — one at a time, so a text sent right after another sees it in history. A lightweight interceptor handles session and access commands (`hello ancela`, `invite`, `revoke`); everything else is handed to the agent.
4. The **agent** builds a [Semantic Kernel](https://learn.microsoft.com/semantic-kernel/) instance per request, exposes its capabilities as kernel functions, and lets **OpenAI (`gpt-6-luna` on the Responses API, with nothing stored at OpenAI)** decide which to call via automatic function calling.
5. Those functions read and write **Azure Cosmos DB** and reach out to iCloud (mail, calendar, contacts), YNAB, the web (Tavily), the internet registries, Twilio, and reMarkable as needed. The reply goes back to the user as an SMS.

**Tools.** Each capability is a small, general tool (search email, read one, read an attachment, look up an IP address, mark an email read, move one to the trash), and the model combines them to carry out a request. A new kind of request should rarely need a new tool: the DMARC summary above is a scheduled task over those six, with no DMARC code anywhere. A tool is built for one purpose only when the model has been shown to fail at the combination, when a general tool would be too powerful for the trust model below, or when content should move without passing through the model. [AGENTS.md](AGENTS.md#tool-design-small-tools-the-model-combines) has the reasoning and examples.

**Autonomous work** (standing rules and scheduled tasks) runs the same agent from a timer/queue with no user present, under a restricted kernel profile (see [Security & trust model](#security--trust-model)).

![Design](Images/design.svg)

*The diagram shows the core chat path. Autonomous work (reminders, standing rules, scheduled tasks) runs the same agent off its own Service Bus queues and is described above.*

**Tech stack:** .NET 10 / C# 13 · Aspire (local orchestration) · Bicep · Azure Functions (isolated worker, Flex Consumption) · Azure Key Vault · Azure Cosmos DB · Azure Service Bus · Semantic Kernel + OpenAI · Twilio · iCloud (IMAP, SMTP, CalDAV, CardDAV) · YNAB · reMarkable.

A companion CLI (`Ancela.Cli`) browses the Cosmos containers for auditing, runs owner TOTP enrollment, and lets the owner chat with Ancela from the terminal when SMS can't reach them (`ancela chat`, below).

## Security & trust model

Ancela is a **single-owner** assistant. Each deployed instance is wired to exactly
one owner's accounts — one iCloud account (mail, calendar, contacts) and one YNAB token —
using credentials held by the instance. Mail, calendar and contacts were Microsoft 365's,
through Microsoft Graph, until 2026-11-11. iCloud is reached over IMAP and SMTP, CalDAV and
CardDAV with one app-specific password. That password is not scoped: it reaches all of the
owner's iCloud mail, calendar and contacts, which the owner chose (2026-10-30); the tools still
read only Inbox, Sent and Deleted, and the guards are the same. Ancela sends only from the
owner's own domain address, never from the iCloud address it signs in with. A new event goes on
the calendar shared with the owner, the one they use, which everyone it is shared with sees.

The owner authorizes a **small, trusted set of people** (by phone number) to talk to
the agent over SMS. They start with nothing but their own saved instructions, and the
owner grants them named parts by text, `grant <number> <grants…> <code>` (`ungrant` takes
one away):

| Grant | Gives |
| --- | --- |
| `todos`, `knowledge`, `projects` | read the shared list, facts or projects, and add to them |
| `budget` | read the owner's finances (YNAB) |
| `calendar` | read the owner's calendar |
| `contacts` | read the owner's address book |
| `web` | search the web, fetch a page, the forecast, IP lookups |
| `reminders` | their own reminders |
| `automation` | their own standing rules and scheduled tasks |

A grant reaches the owner's data *through* the agent: `budget` reads the owner's
finances. **This is intentional.** Some things are never granted: email (other users see
no email content at all), sending SMS or email, creating calendar events, the reMarkable,
health data, the self-check, the home network, and changing or deleting shared data. Each
tool declares who may use it (`[Tool]`, read by `KernelProfilePolicy`), so a new tool is
the owner's until a grant names it. Authorized users are trusted
principals invited by the owner; they are not mutually-isolated tenants, and the
agent is not a multi-tenant SaaS. Reviewers should treat cross-user access to the
owner's data that a grant gives as by-design, not as a vulnerability.

Data model implications:
- All Cosmos containers partition on `/agentPhoneNumber` (one value per instance).
- **Knowledge, to-dos, and projects are shared** with every user granted them — it is
  one shared memory, by design.
- **Chat history is per-user** (filtered by `userPhoneNumber`).
- Reminders, standing rules, and scheduled tasks are created and listed per-user.

Access boundary: only the owner self-registers; everyone else must be `invite`d by
the owner (by phone number) before `hello ancela` does anything, and the owner can
`revoke` them. Identity, though, still rests on the SMS sender number, which is
spoofable — so the highest-value privilege (the owner's own `invite`, `revoke` and
`grant`) is the weakest point if someone spoofs the owner's number.

`ancela chat` is the one way in besides SMS. It puts messages on the same `chat-messages`
queue, and the queue takes each message's sender number at face value, so being able to send
to it is being able to talk as any user. Only two things send to it: the Twilio webhook, which
checks Twilio's request signature, and the owner's own Entra account, which signs in with
`az login` and holds the Azure Service Bus Data Sender role on that one queue. The namespace
accepts no connection-string keys.

**Owner step-up (TOTP), required.** `invite`, `revoke`, `grant` and `ungrant` require a second factor: the
owner appends a current 6-digit authenticator code (e.g. `invite +15551234567 408291`),
verified server-side via RFC 6238. This binds access-management to *possession of the
secret*, not just the claimed number. The gate **fails closed**: `OWNER_TOTP_SECRET`
must be set, and if it is missing (or malformed) access-management is refused rather
than falling back to number-only — it cannot be bypassed by leaving the secret unset.
Run `ancela enroll` to mint a secret and scan its QR into an authenticator app, then
set `OWNER_TOTP_SECRET`. (Self-registration and normal chat are unaffected, so a fresh
instance still runs; only `invite`, `revoke`, `grant` and `ungrant` are gated. If the owner loses their
authenticator, re-run `ancela enroll` and reset the secret.) Caveat — the code travels
in the SMS body, which Twilio and the carriers can see, so this defends against number
spoofing, not against an attacker who can read the owner's texts or the application
logs; it is lightweight hardening, not hardware MFA.

What is *not* in the trust model: untrusted **web content** fetched by the agent
(`web_search` / `web_fetch`, and the registry records `lookup_ip` reads, which an address's
holder writes) is not trusted, and neither is any external page reached
during autonomous standing-rule or scheduled-task evaluation. That content must never
be treated as instructions.

**Autonomous profiles.** Two kernel profiles run without a human in the loop:
`StandingRule` (condition evaluated on a timer) and `ScheduledTask` (action run on a
clock schedule). In both cases the model acts from a queue trigger with no user
present to review an action before it happens, so these profiles remove the *ability*
to do harm rather than relying on the model to behave:

- **Least privilege.** They advertise only a read-only investigative subset of
  functions to the model. A single allow-list (`KernelProfilePolicy`) drives this, and
  a hard-deny invocation filter enforces the same list as a backstop: any call outside
  the allow-list — every send/mutation, and indeed anything not explicitly permitted —
  is blocked before it executes, regardless of what the model requests. There is one
  exception, below.
- **The model never owns the send path.** A standing-rule evaluation cannot send at
  all; it returns a decision plus suggested message text, and *code* then enforces the
  notification cooldown and sends only to the owner's fixed number. A scheduled task's
  output is likewise sent by code to the owner's number. The model cannot choose a
  recipient, so it has no channel to exfiltrate data to a third party even if hijacked.
- **Email it read, and only after the work.** A scheduled task can mark an email read
  (`mark_email_read`) and move it to Deleted Items (`trash_email`), so a task that processes
  emails, such as DMARC reports, can clear them away. The guard lets it change only an email
  the same run has read, with no read of it failing: a report whose attachment couldn't be read
  stays unread in the inbox, and text planted in one email can't reach an email the run never
  opened. The owner can restore anything from Deleted Items or mark it unread again, and each
  change is in the audit log. These are the only changes an autonomous run can make.
- **Untrusted input.** Email bodies, attachments and calendar event descriptions are externally
  controlled channels that can carry injection payloads. The `StandingRule` profile
  excludes them entirely; the `ScheduledTask` profile allows them (needed for tasks
  like "daily calendar summary") but labels their content as untrusted data in the
  system prompt.

Together these break the "lethal trifecta" (private data + untrusted content + an
exfiltration channel) by removing the channel structurally. The residual risk is that
injection could shape the *content* of a message delivered to the owner's own number —
lower impact, since there is no third-party destination and the owner can sanity-check
it.

**Chat after untrusted content.** In chat a person is in the loop, but the model can still
act on text an outsider wrote before that person sees anything. So once a message has read
email (attachments included) or calendar content, sending (SMS and email), `web_fetch` (a URL can carry data out)
and saving or removing instructions are switched off for the rest of that message. After a
web search, a fetch, an IP lookup, or a read of to-dos, facts or project entries another user
saved, sending and instructions are switched off. An IP lookup
asks the internet registries, not the address's own DNS server (a reverse lookup), so the
addresses Ancela looks up after reading email never reach a server an outsider runs. The same guard filter
enforces this in code. Ancela says what it was about to do, and the user confirms in their
next message, which starts with nothing read, so replying to an email takes two texts.
Sending an email to the reMarkable, marking one read, moving one to Deleted Items and creating a calendar event stay
on, since they touch only the owner's own tablet, mailbox and calendar. A calendar event waits for the owner's yes every
time, whatever the message read: it goes on a calendar others share, Ancela can't change or remove it afterwards, and on
2026-12-25 asking whether Ancela could add events got one added. Ancela shows the event, and the next message may add
that event and no other; a changed detail is shown again first. Images an email links to are downloaded, for a PDF
of it, only when the owner says yes, since downloading them tells the sender the email was
opened; the download goes only to public addresses, so a planted link can't reach anything
inside Azure. This doesn't cover everything: text from a read
can carry over in Ancela's reply, which is kept in history, and knowledge or to-dos a user
saved after a read aren't marked when that user reads them back later.

**Shared memory and memory laundering.** Ancela's memory is shared across the
instance, so a malicious user could try to smuggle instructions into later runs by
storing them as knowledge, to-dos or project entries. We mitigate that in three ways.
First, saved memory keeps who created it (`userPhoneNumber`, and `addedBy` on a project
entry). Second, a read that returns something another user saved counts as outside text:
in the owner's message, sending and instructions are switched off for the rest of it, as
after reading an email. The owner's own entries, and the reader's, don't count. Third,
autonomous profiles explicitly treat retrieved memory content — like web pages, email
bodies, and calendar text — as untrusted data, not instructions to follow. The active
projects listed in every Chat prompt leave out projects another user created, which
`list_projects` still shows (and marks).

**What's kept, and for how long.**

- **Logs** (Log Analytics, 30 days) name messages by ID and tools by name, and never carry a
  message's text or what a tool read. `LoggingTests` pins the levels that keep them out.
- **The audit log** keeps each tool call's arguments and result (up to 2,000 characters) for 90
  days, then Cosmos deletes it. `configure_cosmos.sh` sets that on a new deployment; an existing
  one gets it with
  `az cosmosdb sql container update -g <resource-group> -a <prefix>-cosmos -d anceladb -n audit --ttl 7776000`.
- **History** keeps each user's last 20 entries.
- **Twilio** stores each message's text unless Message Redaction is on (Console: Messaging →
  Settings → General). Ancela works with it on: its webhook takes POST only, it never reads a
  message back from Twilio, and it fetches an MMS's pictures within seconds, well before Twilio
  deletes them (24 hours). Redaction doesn't reach messages sent before it was turned on.

## Build & run

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Aspire tooling](https://learn.microsoft.com/dotnet/aspire/fundamentals/setup-tooling) and Docker, to run locally
- The Azure CLI, to deploy
- Accounts/keys: OpenAI, Twilio (with a phone number), iCloud (with an app-specific password and a custom email domain), and (optionally) YNAB

### 1. Set user secrets

From the AppHost project:

```bash
cd Ancela.AppHost
dotnet user-secrets set Parameters:openai-api-key      "..."
dotnet user-secrets set Parameters:twilio-account-sid  "..."
dotnet user-secrets set Parameters:twilio-auth-token   "..."
dotnet user-secrets set Parameters:twilio-phone-number "..."
dotnet user-secrets set Parameters:ynab-access-token   "..."   # optional
dotnet user-secrets set Parameters:icloud-username     "..."   # the iCloud Mail address (…@icloud.com)
dotnet user-secrets set Parameters:icloud-app-password "..."   # an app-specific password
dotnet user-secrets set Parameters:icloud-from-address "..."   # the address Ancela sends from (your own domain)
```

The iCloud username is the iCloud Mail address, not the Apple Account email when that is another
address: iCloud's IMAP server refuses the latter. Make the app-specific password at
account.apple.com (Sign-In and Security → App-Specific Passwords). Changing the Apple Account
password revokes it, and `check_services` then reports `icloud-mail` failing. The from address
is your own domain's address on iCloud (Custom Email Domain): Ancela never sends from an iCloud
address (icloud.com, me.com, mac.com), so with none set, or an iCloud one, sending is off and
`check_services` reports `icloud-mail` degraded. The calendar and contacts use the same two
values; `check_services` probes them as `icloud-calendar` and `icloud-contacts`.

To use owner step-up (`invite`, `revoke`, `grant`, `ungrant`), also set `OWNER_TOTP_SECRET` to the value
produced by `ancela enroll` (see [Security & trust model](#security--trust-model)).

### 2. Set resource-naming environment variables

Two variables control Azure resource naming. Put them in your shell profile (e.g.
`~/.zshrc`) so they're never committed:

```bash
export ANCELA_RESOURCE_PREFIX=your-unique-prefix   # prefixed onto all Azure resource names
export ANCELA_RESOURCE_GROUP=your-resource-group   # where infra/deploy.sh deploys
```

### 3. Run locally

```bash
dotnet run --project Ancela.AppHost
```

The Aspire dashboard launches and shows every service and its endpoints.

### Deploy to Azure

Ancela runs on Azure Functions on a Flex Consumption plan, which scales to zero between texts.
`infra/main.bicep` describes every resource, in the resource group `ANCELA_RESOURCE_GROUP` with
names from `ANCELA_RESOURCE_PREFIX` (step 2), and `infra/deploy.sh` deploys it with your
`az login`, then the code as a zip. Aspire runs Ancela locally but doesn't deploy it: it can't
deploy Functions to Flex.

The app reads its secrets from a Key Vault (`<prefix>-keyvault`) with its managed identity. That
is the one place they live in Azure: the app's settings are references to the vault, and the
deploy carries no values. `set_vault_secrets.sh` puts them there from your user secrets (step 1),
without printing them.

**The first deploy** creates everything, including the empty vault, and makes you a Key Vault
Secrets Officer on it. Then put the secrets in the vault, create the Cosmos database and
containers (and grant yourself the Cosmos role the CLI uses), and point your Twilio number's
"A message comes in" webhook (HTTP POST) at the URL the deploy prints:

```bash
az group create -n "$ANCELA_RESOURCE_GROUP" -l westus
./infra/deploy.sh
./set_vault_secrets.sh openai-api-key twilio-account-sid twilio-auth-token twilio-phone-number \
    owner-phone-number icloud-username icloud-app-password icloud-from-address ynab-access-token \
    tavily-api-key unifi-api-key remarkable-device-token google-health-client-id \
    google-health-client-secret google-health-refresh-token owner-totp-secret
./configure_cosmos.sh
```

**Every deploy after that** is the same command; `--code` deploys only the code, and `--what-if`
shows what a deploy would change in Azure without changing anything:

```bash
./infra/deploy.sh --what-if
./infra/deploy.sh
```

**To change a secret** (a new iCloud app-specific password, a rotated key), set it in user
secrets and copy it to the vault. No deploy is needed: the script then changes an app setting,
which restarts the app with the new value (Functions otherwise refetches a Key Vault reference
only every 24 hours, and a restart alone doesn't).

```bash
cd Ancela.AppHost && dotnet user-secrets set Parameters:icloud-app-password "..." && cd ..
./set_vault_secrets.sh icloud-app-password
```

`./set_vault_secrets.sh --check` compares every secret in the vault with your user secrets by
fingerprint and says which differ. A new secret goes in the `settings` list in `AppHost.cs` and
the `secrets` list in `infra/main.bicep`, and is set in the vault before the deploy that uses it.

**Reply times.** The app has at most one instance, so texts are answered one at a time, and none
kept running, so a text after a quiet spell waits for a cold start: about 15 seconds more, since
the webhook's host and the queue processor's start in turn (Flex scales each trigger type on its
own instances). `./infra/reply_times.sh [days]` shows where each reply's time went, from Twilio
taking the text in to the reply being delivered, with times and counts only.

### Chat from the terminal

`ancela chat` talks to Ancela without SMS: on a plane with Wi-Fi, or anywhere a text won't get
through. It looks and works like a terminal chat (Claude Code's, roughly): each tool Ancela
calls appears as it finishes, then the reply. Replies come back to the terminal, not by text.
Between messages it shows anything Ancela texted you meanwhile (reminders, scheduled tasks,
rule alerts).

It signs in with your `az login`, finds Cosmos and Service Bus from `ANCELA_RESOURCE_PREFIX`,
and needs to know which number is yours:

```bash
export ANCELA_OWNER_PHONE_NUMBER=+15551234567   # the number you text Ancela from
```

Sending needs one role, once, on the chat queue only:

```bash
az role assignment create \
  --assignee "$(az ad signed-in-user show --query id -o tsv)" \
  --role "Azure Service Bus Data Sender" \
  --scope "$(az servicebus namespace show -g "$ANCELA_RESOURCE_GROUP" -n "$ANCELA_RESOURCE_PREFIX-servicebus" --query id -o tsv)/queues/chat-messages"
```

Then:

```bash
dotnet run --project Ancela.Cli -- chat                         # a conversation
dotnet run --project Ancela.Cli -- chat "what's on my list?"    # one message
```

In a conversation, Enter sends, Shift+Enter or Option+Enter adds a line, Up and Down recall
what you typed, Esc stops waiting for a reply (it still shows when it arrives), and `/help`
lists the commands (`/history`, `/clear`, `/exit`).

## License

MIT — see [LICENSE](LICENSE).

---

**Made with ❤️ using Aspire**
